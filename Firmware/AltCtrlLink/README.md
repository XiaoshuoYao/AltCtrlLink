# AltCtrlLink (Arduino / ESP32)

Device-side half of the AltCtrl WiFi link. Speaks **protocol v1** over UDP port **47600** to the
Unity package `com.altctrl.link`.

**First time?** Open *File → Examples → AltCtrlLink → ButtonLed*. It needs no wiring on a typical
ESP32 DevKit.

- [Project README](https://github.com/XiaoshuoYao/ArduinoUnity#readme): getting started, with or
  without a board
- Wire format specification: [`PROTOCOL.md`](../../PROTOCOL.md) (in the repository, not in the ZIP)
- Installation, flashing and network troubleshooting: [`Firmware/README.md`](../README.md) (same)

Made by Xiaoshuo Yao, MIT licensed. Meant for games with low-voltage inputs and LEDs on a network
you control: protocol v1 has no authentication or encryption, and data packets can be lost.

Requires **ESP32** with the `esp32` Arduino core (developed against 3.2.0; the 2.x LEDC API is
handled by the examples). No external library dependencies — no ArduinoJson, no `String` in any
repeating path, no dynamic allocation.

---

## The whole API

```cpp
#include <AltCtrlDevice.h>

const int BUTTON_PIN = 0;    // BOOT button on a classic ESP32 DevKit
const int LED_PIN    = 2;    // on-board LED on many DevKits
const int KNOB_PIN   = 34;   // potentiometer; use an ADC1 pin (32-39), ADC2 conflicts with WiFi

AltCtrlDevice device;
int iAngle = -1;

void handleOutput(const char* name, const AltCtrlValue& v) {
  if (strcmp(name, "led") == 0) analogWrite(LED_PIN, v.asInt());
}

void setup() {
  Serial.begin(115200);
  pinMode(BUTTON_PIN, INPUT_PULLUP);

  // ---- identity -------------------------------------------------------
  device.setRole("steering_wheel");        // REQUIRED. Unity matches slots on this string
  device.setName("Wheel-01");              // optional display name
  device.setFirmwareVersion("1.0.0");      // optional, shown in the device list

  // ---- schema ---------------------------------------------------------
  // addInput(name, type, rateHz = 60, min = 0, max = 0, unit = "")  -> index, or -1
  iAngle = device.addInput("angle", ALTCTRL_F32, 60, -1.0f, 1.0f, "norm");
  device.addInput("button", ALTCTRL_BOOL, 60);

  // addOutput(name, type) -> index, or -1
  device.addOutput("led", ALTCTRL_U8);

  device.onOutput(handleOutput);

  // ---- go -------------------------------------------------------------
  device.begin("YOUR_SSID", "YOUR_PASSWORD");  // connectTimeoutMs defaults to 20000
}

void loop() {
  device.set(iAngle, analogRead(KNOB_PIN) / 4095.0f * 2.0f - 1.0f);  // by index: hot path
  device.set("button", digitalRead(BUTTON_PIN) == LOW);              // by name: simpler
  device.update();                         // MUST be called every loop; never blocks
  delay(5);
}
```

`set()` has `float`, `int32_t` and `bool` overloads. Cast other integers, as in
`device.set("level", (int32_t)level)`; a plain `int` can be ambiguous.

**Types:** `ALTCTRL_U8`, `ALTCTRL_I8`, `ALTCTRL_U16`, `ALTCTRL_I16`, `ALTCTRL_U32`, `ALTCTRL_I32`,
`ALTCTRL_F32`, `ALTCTRL_BOOL`.

**Status accessors:** `isWifiConnected()`, `isClaimed()`, `deviceId()` (the MAC, `"A4:CF:12:…"`),
`role()`, `localIP()`, `broadcastIP()`, `sessionId()` (0 while idle), `inputCount()`,
`outputCount()`, `schemaHash()`, and `setDebug(bool)` to silence the serial logging.

Everything declared in `AltCtrlDevice.h` is the **complete** public v1 surface. Within protocol v1
existing signatures never change or disappear; additions (such as `add()` in 0.5.1) are purely
local helpers and never touch the wire format.

---

## Sending sensor data

**`set()` only writes a value cache. It never sends.** The packet goes out on `update()`'s own
tick, which takes a full snapshot of every declared input. So a sketch cannot flood the network
however often it calls `set()`; `set()` is legal while unclaimed (it just writes the cache); and
there is no dirty flag to get wrong — a full-update packet would not look at one anyway.

**One stream, one rate.** A device has exactly one INPUT stream and its packet rate is the
**maximum** of every input's declared `rate`, capped at `ALTCTRL_INPUT_MAX_RATE_HZ` (100). The
per-field `rate` is sampling/freshness metadata for the UI: protocol v1 has no partial updates, so
different fields cannot have different packet intervals. See the note in
[`PROTOCOL.md` §7.1](../../PROTOCOL.md).

Declaring every rate as 0 means "this device sends no INPUT", which is legal — an output-only
device still gets a schema and can still fill a slot.

Scheduling is catch-up: the next deadline advances by exactly one period, so the long-term average
holds despite the few milliseconds of jitter a `delay(5)` loop adds — but a stall longer than four
periods re-aligns instead of firing a burst. The period is kept in microseconds (`1e6 / rate`), so
60 Hz really is 60 Hz rather than the 62.5 Hz a 16 ms period would give. Individual intervals still
jitter by the loop's `delay()`; judge the rate to ±15%, not to the decimal.

**Keep `loop()` short.** Unity marks a binding's input **Stale** once nothing has arrived for
`max(4 periods, 250 ms)` — 250 ms at 60 Hz, 400 ms at 10 Hz. A `delay()`, blocking sensor read or
long `Serial` dump in `loop()` that runs past that shows up in the game as stale input, even
while the session itself stays alive.

**Short events and counters.** INPUT is a periodic snapshot: whatever starts and ends between two
packets — or inside a packet lost on the air — never reaches Unity. Two things help:

- `bool` inputs **latch**: a `set(true)` is held until at least one INPUT packet has carried it, so
  a tap shorter than one period is still seen (unless that one packet is lost).
- When **every** event matters (presses to count, encoder detents), declare an integer input and
  call `add()` instead of `set()`. The wire then carries a running total, and Unity reads the
  difference with `AltCtrlCounter`, which is exact however many packets were missed:

```cpp
int iPresses = device.addInput("presses", ALTCTRL_U16, 60);   // u16 wraps at 65536 — fine
int iDetents = device.addInput("detents", ALTCTRL_I32, 60);   // encoder: signed running position
// in an ISR-free loop or after debouncing:
if (pressedEdge) device.add(iPresses, 1);
device.add(iDetents, encoderStepsSinceLastLoop);              // +/-
```

A counter only has to survive half its range between two packets Unity accepts (128 for 8-bit,
32768 for 16-bit), so `u16`/`i32` are the safe defaults.

On the Unity side the two land in different places. A latched `bool` is an ordinary value, so
anything that reads values — including an Input System bridge exposing it as a button — sees the
short tap. A counter is not a button: read it from the slot's binding with `AltCtrlCounter`, in
game code, rather than binding it to an input action.

**Payload size** is `4 + sum(sizeof(type))` bytes plus the 12-byte header. The `SensorStream`
example's three fields come to 11 + 12 = 23 bytes. The worst case v1 permits — 32 fields of 4
bytes — is 132 + 12 = 144 bytes, comfortably inside the 1200-byte cap.

---

## Receiving control data

Register one handler with `onOutput()`. It is called from `device.update()`, on the loop task, so
touching hardware in it is fine:

```cpp
void handleOutput(const char* name, const AltCtrlValue& value) {
  if (strcmp(name, "led") == 0)       analogWrite(LED_PIN, value.asInt());
  else if (strcmp(name, "lamp") == 0) digitalWrite(LAMP_LED_PIN, value.asBool());
}

device.onOutput(handleOutput);
```

`AltCtrlValue` converts on demand: `asFloat()`, `asInt()`, `asBool()`. A field declared `ALTCTRL_U8`
already arrives in 0..255 — Unity saturates out-of-range values before they go on the wire.

**Outputs keep their last value when a session ends**, and the handler is not called. If an LED
should go dark when the game quits, watch `isClaimed()` and reset it, as `examples/ButtonLed` does.

Three things about when it fires:

- **Only on change.** A value identical to the one already held does not call the handler. Unity
  resends the full state every 250 ms as a keepalive, and you do not want those 4 writes a second
  hitting your hardware.
- **Once per field at the start of a session**, so a freshly claimed device is driven to Unity's
  current state rather than sitting at its power-on defaults.
- **It must return promptly.** Nothing drains the UDP receive queue while it runs.

There is no polling accessor for output values. The callback covers the use case, and adding one
would mean a sketch could read a value the handler never saw.

Stale and duplicate packets are filtered before the handler: the payload length must match the
schema, the leading `schemaHash` must match, and the sequence number must be strictly newer
(§4.1). The filter resets when a new session begins, so a new owner's low sequence numbers are not
rejected forever.

---

## Session behaviour

- The device answers a CLAIM whose `role` matches, generates a random non-zero `uint16` session id
  and switches to CLAIMED. It keeps broadcasting ANNOUNCE at 1 Hz throughout, now with
  `status:"claimed"`, `owner` and `sessionId` filled in — that is how *other* Unity instances see
  who holds it.
- A CLAIM from any other endpoint is answered with **BUSY**. A CLAIM from the *same* endpoint with
  a new seq is idempotent: the same session id comes back and the owner label is refreshed.
- A `role` mismatch, or a CLAIM with no `role` at all, is answered with **ACK `ok:false`**, not
  BUSY.
- RELEASE is ACKed and the device is idle on the spot. Losing the owner's heartbeat for 2500 ms, or
  losing WiFi, ends the session too.
- A retransmitted RELIABLE message (same source endpoint, msgType and seq within 3 s) only causes
  the cached ACK to be re-sent; side effects are never re-applied. BUSY replies are deliberately
  not recorded, so a rejected CLAIM's retransmits each get their own BUSY.
- **SCHEMA is reliable, data is not.** SCHEMA is retransmitted every 200 ms up to 5 times until
  Unity ACKs it; after that the device gives up but **keeps the session** and keeps streaming, and
  Unity reports "no schema". INPUT and OUTPUT are never retransmitted and never ACKed.

---

## Serial output

`setDebug(false)` silences all of it. Everything is prefixed `[AltCtrl]`.

### Sessions

| Line | Meaning |
|---|---|
| `CLAIM from <ip>:<port> claimer="<label>" role ok -> session <id>` | A session was granted |
| `CLAIM from ... -> session <id> (idempotent)` | The current owner re-claimed; the session id is unchanged |
| `CLAIM from ... rejected (role mismatch: device is <role>)` | ACK `ok:false` was sent |
| `BUSY -> <ip>:<port> (owned by "<label>", session <id>)` | Somebody else tried to claim |
| `duplicate 0x02 seq=<n> from <ip>:<port>, re-ACK only (session unchanged)` | Dedup hit — no side effect re-applied |
| `RELEASE from <ip>:<port> reason="user"` | An explicit release arrived |
| `heartbeat session <id>  rx=<n> tx=<n>` | Every 10th inbound heartbeat (~5 s), both directions |
| `session ended (<reason>) -> idle` | `release` / `peer heartbeat timeout` / `wifi lost` / `ip changed` |
| `IP changed <old> -> <new>, rebinding` | DHCP gave a new address without dropping WiFi; socket and broadcast rebuilt, device must be re-assigned |
| `UDP bound on port 47600 (retry)` | An earlier bind failed and the 1 s retry succeeded |

### Schema and data

| Line | Meaning |
|---|---|
| `SCHEMA -> <ip>:<port> (len=N, hash=0x........, in=3 out=1)` | Sent after the CLAIM ACK |
| `SCHEMA acked (seq=<n>)` | Unity ACKed it; retransmission stopped |
| `SCHEMA not acknowledged after 5 retries (session continues; ...)` | All retransmits were lost. The session stays up and INPUT keeps flowing; Unity will report "no schema" |
| `SCHEMA too large (n inputs / m outputs), not sent` | The JSON did not fit. Half a JSON object is never sent — it would only make the other end throw |
| `INPUT tx=<n> seq=<n> rate=<hz>Hz` | Roughly every 5 s, not per packet |
| `OUTPUT stream open (seq=<n>, <n> field(s))` | The first OUTPUT packet of a session arrived |
| `OUTPUT dropped: <n> byte payload, expected <n>` | Length disagrees with the schema |
| `OUTPUT dropped: schemaHash 0x... != 0x...` | The two ends disagree about the schema |
| `WARNING: a reliable send was still pending; it is being replaced` | Should not happen in v1 (one SCHEMA per session); a safety net, not a design |

---

## Examples

| Sketch | What it covers |
|---|---|
| `examples/ButtonLed` | **Start here.** One button, one LED, an optional knob. Pairs with the Unity **QuickStart** sample |
| `examples/SensorStream` | The hardware acceptance sketch — three inputs at 30 Hz, one `led` output on GPIO2. Also pairs with **QuickStart** |
| `examples/BasicAnnounce` | Discovery and claim sessions only, with no inputs or outputs |

All of them read WiFi credentials from a `secrets.h` next to the sketch. Copy `secrets.h.example` to
`secrets.h` and fill it in; the real file is gitignored and is excluded from the distributed ZIP,
so credentials never ship.

---

## Implementation notes

- **No `String` in any repeating code path.** All identity strings live in fixed `char` buffers
  sized `limit + 1`; setters truncate over-long input rather than overflowing (see
  [`PROTOCOL.md` §9](../../PROTOCOL.md) for the limits).
- **No dynamic allocation**, no JSON library dependency. Outgoing JSON is built with `snprintf` and
  the truncation return value is checked — a truncated payload is dropped rather than transmitted.
  Incoming JSON is read by `AltCtrlJson.h`, a ~150-line flat-object scanner: across all of protocol
  v1 the device only ever needs two string fields out of one message, and PROTOCOL.md §6.0
  guarantees flat objects. It is a real scanner, not `strstr` — a key is only matched at a key
  position, never inside a value.
- **Anything a peer sends is sanitised before it is stored.** `claimer` becomes `owner`, which is
  pasted verbatim into every ANNOUNCE, so a label containing a quote or a backslash would make that
  broadcast unparseable and the device would disappear from *every* Unity instance's list.
  `altctrlSanitizeLabel()` reduces it to printable ASCII minus `"` and `\`. The ACK sent on a role
  mismatch quotes the device's *own* role, never the one the peer supplied.
- **All timing uses unsigned `millis()` subtraction** (`(uint32_t)(now - last) >= interval`), so the
  ~49.7-day wraparound is handled automatically. `update()` never blocks.
- **`WiFi.setSleep(false)`** is applied in `begin()`; modem sleep otherwise adds 100–300 ms of UDP
  jitter.
- The MAC address is read immediately after `WiFi.mode(WIFI_STA)`, so `deviceId()` is valid even
  when the initial connection times out.
- Incoming packets are drained and header-parsed every `update()` so the lwIP receive buffers
  cannot fill up, then dispatched by msgType. The source endpoint is captured immediately after
  `parsePacket()`, before any reply is sent — `beginPacket()` clobbers `WiFiUDP`'s remote fields.
- `update()` re-reads `millis()` after `pumpReceive()`. Timestamps that `pumpReceive()` may have
  just refreshed must never be subtracted from a `now` sampled before it: unsigned wraparound would
  turn the negative delta into ~4.29e9 and tear a session down in the very update that created it.

## Compile-time options

| Macro | Effect |
|---|---|
| `ALTCTRL_USE_LIMITED_BROADCAST` | Broadcast to `255.255.255.255` instead of the subnet-directed address. Only needed on APs that drop subnet-directed broadcast — see [`../README.md`](../README.md) troubleshooting |
