# AltCtrl Link — Protocol v1

Single source of truth for the wire protocol spoken between **ESP32 alt-ctrl hardware**
(`Firmware/AltCtrlLink/`) and the **Unity package** (`Packages/com.altctrl.link/`).

Everything in this document is frozen for protocol version 1. The implementation is delivered
across milestones (M1–M4), but the *specification* is complete here — later milestones only fill
in behavior, they do not change the wire format.

| Milestone | Implements |
|---|---|
| **M1** | ANNOUNCE broadcast + Unity discovery list — implemented |
| **M2** | CLAIM / ACK / BUSY / RELEASE / HEARTBEAT — manual claim sessions — implemented |
| **M3** | SCHEMA + INPUT (device → Unity data) — implemented |
| **M4** | OUTPUT (Unity → device data) — implemented; acceptance run on hardware outstanding |

---

## 1. Scope & versioning

- Protocol version **1**. The version byte lives in every packet header (offset 2).
- **A receiver MUST discard any packet whose version byte != 1.** There is no negotiation, no
  downgrade path, no capability handshake. A version mismatch means "firmware and Unity package
  are from different generations" — the correct fix is to update one of them.
- Rejected packets MUST be logged at most once every few seconds (rate-limited). A LAN typically
  carries unrelated UDP broadcast noise (SSDP, mDNS, vendor discovery); unthrottled logging will
  flood the Unity console.
- **Change rules for v1:**
  - Adding a *new optional JSON field* is allowed — receivers MUST ignore unknown JSON fields.
  - Adding a *new msgType* from the reserved ranges is allowed — receivers MUST ignore unknown
    msgTypes.
  - Changing the meaning, type, size, or order of anything already specified here, or changing the
    header layout, or changing the binary data packing rules, **requires bumping the version byte
    to 2**.

---

## 2. Transport & ports

All traffic is **UDP**. There is no TCP connection, no second control channel, and no
out-of-band signalling. Reliability, where needed, is built on top of UDP with explicit ACKs and
retransmission (§4).

### 2.1 Port table

| Role | Port | Bound by | Notes |
|---|---|---|---|
| `ALTCTRL_PORT` | **47600** | **Device**: one UDP socket for its whole lifetime (send + receive). **Unity**: the *discovery* socket. | Also the destination port for all broadcasts. |
| Unity discovery socket | **47600** | Unity, with `SO_REUSEADDR` + `ExclusiveAddressUse = false` | **Receive-only.** Never used to send. Multiple Unity instances on one machine bind it simultaneously. |
| Unity session socket | **ephemeral (bind port 0)** | Unity, one per editor/player instance, `SO_REUSEADDR` **off** | Used from M2 onward to send CLAIM/RELEASE/HEARTBEAT/OUTPUT and receive the device's unicast replies. |

The device only ever opens **one** UDP socket on **one** port (47600) — the "all-UDP,
single-port" convention holds. Unity's ephemeral socket is a *local* OS port, not an additional
protocol port; the device never needs to know it in advance.

### 2.2 Why device replies must NOT be sent to port 47600

On Windows, when several sockets bind the same port with `SO_REUSEADDR`:

- **Broadcast / multicast** datagrams are delivered to **all** of them. (This is what makes
  multi-instance discovery work.)
- **Unicast** datagrams are delivered to **exactly one** of them, and *which one is
  unspecified*.

So if a device unicast its CLAIM-ACK to port 47600, on a machine running two Unity instances the
reply could land in the wrong instance. Therefore:

> **Rule: a device MUST send every unicast reply back to the source endpoint (source IP + source
> port) of the packet it is replying to.** It MUST NOT hard-code 47600 as a reply destination.

Because each Unity instance sends from its own ephemeral session socket, replies are naturally
routed to the right instance.

### 2.3 Broadcast address selection

The device computes a **subnet-directed broadcast** address:

```
broadcast = localIP | ~subnetMask        // e.g. 192.168.1.42 / 255.255.255.0 -> 192.168.1.255
```

Subnet-directed broadcast is preferred: it is not forwarded off-link by sane routers and is
reliably delivered by most AP firmware.

A compile-time fallback to the **limited broadcast** address `255.255.255.255` is available via
the `ALTCTRL_USE_LIMITED_BROADCAST` macro. Some AP/driver combinations drop subnet-directed
broadcast but pass limited broadcast (and vice versa); see `Firmware/README.md` for when to flip
it.

### 2.4 Network assumptions

- Device and PC are on the **same IPv4 subnet** (dedicated router assumption).
- Router **AP isolation / client isolation / multicast-broadcast filtering must be off**.
- ESP32 is **2.4 GHz only**.
- IPv6 is not used by protocol v1.

---

## 3. Packet header

Every packet — control and data alike — starts with a fixed **12-byte** header.
**All multi-byte integers everywhere in this protocol are little-endian.** ESP32 (Xtensa /
RISC-V) and x86-64 are both little-endian, so neither side performs byte swapping. Do **not**
apply `htonl` / `IPAddress.HostToNetworkOrder`.

| Offset | Size | Field | Description |
|---|---|---|---|
| 0 | 2 | `magic` | `0x41 0x43` — ASCII `'A'`, `'C'` |
| 2 | 1 | `version` | Protocol version. v1 = `0x01` |
| 3 | 1 | `msgType` | See the message catalog (§5) |
| 4 | 4 | `seq` | `uint32` LE, sender-side sequence number. Two independent domains — see §4.1 |
| 8 | 2 | `sessionId` | `uint16` LE. **Per-message rules in §4.2** — 0 for ANNOUNCE / CLAIM / CLAIM-ACK / BUSY |
| 10 | 1 | `flags` | bit0 `RELIABLE`, bit1 `JSON`, bit2 `RETRANSMIT`; all other bits reserved, MUST be 0 |
| 11 | 1 | `reserved` | MUST be written as 0. Receivers MUST NOT validate it (reserved for v2) |

### 3.1 Flags

| Bit | Value | Name | Meaning |
|---|---|---|---|
| 0 | `0x01` | `RELIABLE` | Sender expects an ACK and will retransmit until it gets one (§4.3) |
| 1 | `0x02` | `JSON` | Payload is UTF-8 JSON. Set on all control messages (0x01–0x0F) |
| 2 | `0x04` | `RETRANSMIT` | This is a retransmission of an earlier packet with the same `seq` |

### 3.2 Receive validation order (mandatory)

Validate in exactly this order and drop on the first failure:

1. `length >= 12`
2. `buf[0] == 0x41 && buf[1] == 0x43`
3. `buf[2] == 1` — else drop and emit a **rate-limited** warning
4. `msgType` is a known type — else drop silently
5. `length <= 1200` (§9) — else drop and count as dropped
6. For session messages only (§4.2): `sessionId` matches the live session — else drop

> **Note (added with M2):** for a control message carrying the `RELIABLE` flag, the
> `(source endpoint, msgType, seq)` dedup check of §4.1 (from 0.5.1 the Unity key also includes
> `sessionId`; see the note under §4.4) MUST run **before** the step-6 sessionId
> validation; on a hit, resend the cached ACK once and perform no side effects. Otherwise a
> retransmission arriving after a RELEASE has been processed — the session now void — is dropped
> at step 6, the sender never receives its ACK, and it reports a false failure after exhausting
> all 5 retries. Dedup applies **only** to control messages with the `RELIABLE` flag: unreliable
> control messages (ANNOUNCE / HEARTBEAT / BUSY) neither produce an ACK nor are ever
> retransmitted, so recording them in the 8-slot table would merely evict the entries that
> actually need it.
>
> This clarifies local processing order and applicability only. No field, timing constant or
> packing rule changes, so the §1 version-bump rule is not triggered.

### 3.3 Example: a real ANNOUNCE packet (hexdump)

Header `41 43 01 01 | 01 00 00 00 | 00 00 | 02 | 00`
= magic `AC`, version 1, msgType `0x01` (ANNOUNCE), seq 1, sessionId 0, flags `JSON`, reserved 0.

```
0000  41 43 01 01 01 00 00 00 00 00 02 00 7B 22 64 65  |AC..........{"de|
0010  76 69 63 65 49 64 22 3A 22 41 34 3A 43 46 3A 31  |viceId":"A4:CF:1|
0020  32 3A 33 34 3A 35 36 3A 37 38 22 2C 22 72 6F 6C  |2:34:56:78","rol|
0030  65 22 3A 22 73 74 65 65 72 69 6E 67 5F 77 68 65  |e":"steering_whe|
0040  65 6C 22 2C 22 73 74 61 74 75 73 22 3A 22 69 64  |el","status":"id|
0050  6C 65 22 2C 22 70 72 6F 74 6F 63 6F 6C 22 3A 31  |le","protocol":1|
0060  2C 22 66 77 22 3A 22 30 2E 31 2E 30 22 2C 22 6E  |,"fw":"0.1.0","n|
0070  61 6D 65 22 3A 22 57 68 65 65 6C 2D 30 31 22 2C  |ame":"Wheel-01",|
0080  22 75 70 74 69 6D 65 4D 73 22 3A 31 32 33 34 35  |"uptimeMs":12345|
0090  36 2C 22 6F 77 6E 65 72 22 3A 22 22 2C 22 73 65  |6,"owner":"","se|
00A0  73 73 69 6F 6E 49 64 22 3A 30 7D                 |ssionId":0}|
```

Total 171 bytes: 12 header + 159 JSON. **There is no trailing NUL** — the JSON terminator is not
transmitted and is not counted in the datagram length.

---

## 4. Sequence numbers, reliability, sessions

### 4.1 Sequence numbers — two domains, two different rules

Each endpoint keeps **two independent counters**, both starting at 1 and wrapping naturally as
`uint32`:

| Domain | Counter | Covers msgType | Receiver rule |
|---|---|---|---|
| **Control** | `controlSeq` | `0x01`–`0x0F` | **No monotonic / stale check.** Used only for `(source endpoint, msgType, seq)` **duplicate detection**: if the triple matches one of the last 8 recorded triples → treat as a retransmission: **re-send the ACK once, do NOT re-apply the side effects**. Otherwise process normally and record the triple. |
| **Data** | `dataSeq` | `0x10`+ | **Monotonic check:** accept only if `(int32)(seq - lastSeqForThisType) > 0`; otherwise drop (out-of-order / late packet). Signed-difference arithmetic handles wraparound automatically. |

Two consequences that implementations **must** honor:

- A retransmitted reliable control message **reuses the same `seq`**. That is precisely why the
  control domain does duplicate-detection instead of a monotonic check. Applying the monotonic
  rule to control messages would drop retransmissions *before* dedup runs, so a lost ACK could
  never be recovered. **This is forbidden.**
- **ANNOUNCE is a special case**: it is an unreliable control message and the receiver
  (Unity) performs **no discard decision at all** based on its `seq` — neither dedup nor
  comparison. `seq` is used only for logging and packet-loss statistics.
  Reason: a device reboot resets `controlSeq` to 1. Under a monotonic rule the rebooted device
  would look like it was sending stale packets and would stay invisible for ~4.3 billion packets.
  **Never write `if (seq <= lastSeq) return;` in the ANNOUNCE path.**

### 4.2 `sessionId` — per-message header rules (mandatory)

The session ID is generated **by the device** when a CLAIM succeeds: a random non-zero `uint16`.

| Message | Header `sessionId` | Receiver validates it? | Notes |
|---|---|---|---|
| ANNOUNCE | **always 0** | no | Session info travels in the JSON body only |
| CLAIM | **always 0** | no | There is no session yet during the handshake |
| ACK (for a CLAIM) | **always 0** | no | The **new** session ID is returned in the JSON `sessionId` field |
| BUSY | **always 0** | no | Otherwise the claimer (whose current session is 0) would drop BUSY by the mismatch rule and the CLAIM could only time out |
| ACK (for an in-session message) | that session's ID | **yes** | |
| HEARTBEAT / RELEASE / SCHEMA / INPUT / OUTPUT | that session's ID | **yes — mismatch ⇒ drop** | These five (plus in-session ACK) are the "session messages" |

- The device's ANNOUNCE **JSON** `sessionId` field carries the current session ID while claimed
  (display only). The **header** field stays 0.
- BUSY's JSON does **not** carry the current owner's session ID. If a future revision adds it, it
  MUST be documented as "the current owner's session ID — display/diagnostics only, never
  validated".

### 4.3 Reliability

- Messages sent with the `RELIABLE` flag are retransmitted every `CONTROL_RETRY_MS` (200 ms),
  **reusing the same `seq`**, up to `CONTROL_MAX_RETRIES` (5) times — about 1 s total — then the
  send is abandoned and reported as a failure to the caller.
- Retransmissions set the `RETRANSMIT` flag so a receiver can distinguish them in logs.
- The receiver ACKs every RELIABLE message. On a duplicate (§4.1), it re-sends the ACK but does
  **not** re-apply the side effects.
- ACK itself is never RELIABLE (that would recurse).
- Unreliable messages (ANNOUNCE, HEARTBEAT, BUSY, INPUT, OUTPUT) are never retransmitted.

### 4.4 Session lifecycle

```
device: IDLE
   |  receives CLAIM (its role matches, and it is idle)
   v
device: generates sessionId = random non-zero uint16
        replies ACK { ackType:2, ackSeq:<claim seq>, ok:true, sessionId:<new> }   (header sessionId = 0)
        ANNOUNCE status flips to "claimed", owner = claimer label
   |
   |  <-- HEARTBEAT both ways every 500 ms; SCHEMA / INPUT / OUTPUT flow -->
   |
   +-- Unity sends RELEASE (header sessionId = live session) -> device ACKs, returns to IDLE
   +-- no peer heartbeat for SESSION_TIMEOUT_MS (2500 ms)  -> both sides drop to IDLE / lost
   +-- device reboots (uptimeMs goes backwards in ANNOUNCE) -> Unity treats the session as lost
```

A session ID is invalid the moment the session ends. Packets bearing a stale session ID are
dropped by the §4.2 rule.

> **Note (added with 0.5.1):** the Unity receiver applies these rules more strictly than the
> sections above spell out. Every one of them is something a conforming device already does; none
> changes a field, a timing constant or a packing rule, so the §1 version-bump rule is not
> triggered.
>
> - **Routing is by full endpoint and session.** An inbound packet belongs to a session only if
>   its source IP **and port** equal the endpoint the CLAIM was sent to, and its header
>   `sessionId` equals that session's. A packet with header `sessionId` 0 (the CLAIM's ACK, or
>   BUSY — §4.2) is routed only to a session that is still *claiming*, so a stale record at a
>   DHCP-reused address cannot capture it. A device must therefore send every reply from the
>   socket bound to `ALTCTRL_PORT` (§2.1), the one it sends everything else from.
> - **The RELIABLE dedup key includes `sessionId`** — `(source endpoint, msgType, seq, sessionId)`
>   — so a reused seq in a new session is not mistaken for a duplicate from the old one.
> - **SCHEMA must carry `RELIABLE`**, and its `role` must equal the role that was claimed;
>   otherwise it is ignored or rejected (§6.6).
> - **A reboot needs two samples.** `uptimeMs` is compared wrap-aware, as a `uint32` millis()
>   counter. One ANNOUNCE that goes backwards only marks a *candidate* restart (it may simply be a
>   reordered datagram); the restart is declared when a second, different ANNOUNCE also lies
>   behind the accepted value and ahead of the candidate. `uptimeMs` must therefore be monotonic
>   wrap-aware milliseconds since boot, never reset while running.

While a device is CLAIMED it **keeps broadcasting ANNOUNCE** at 1 Hz (with
`status:"claimed"`), so other Unity instances can see that it exists and who owns it.

---

## 5. Message catalog

Control messages occupy `0x01`–`0x0F` and always carry a **JSON** payload with the `JSON` flag
set. Data messages occupy `0x10`+ and always carry a **binary** payload.

| Value | Name | Direction | Payload | Reliable | Implemented in |
|---|---|---|---|---|---|
| `0x01` | ANNOUNCE | device → broadcast | JSON | no | **M1** |
| `0x02` | CLAIM | Unity → device | JSON | yes | M2 |
| `0x03` | ACK | both ways | JSON | no | M2 |
| `0x04` | BUSY | device → Unity | JSON | no | M2 |
| `0x05` | RELEASE | Unity → device | JSON | yes | M2 |
| `0x06` | SCHEMA | device → Unity | JSON | yes | M3 |
| `0x07` | — | reserved | | | |
| `0x08` | HEARTBEAT | both ways | JSON | no | M2 |
| `0x09`–`0x0F` | — | reserved (probes, error codes, …) | | | |
| `0x10` | INPUT | device → Unity | binary | no | M3 |
| `0x11` | OUTPUT | Unity → device | binary | no | M4 |
| `0x12`–`0xFF` | — | reserved | | | |

---

## 6. Control messages (JSON)

### 6.0 JSON constraints (mandatory for all control messages)

The Unity side decodes with `UnityEngine.JsonUtility`, which is deliberately limited. Every JSON
payload in this protocol MUST therefore be:

- a **flat object**, or an object containing **arrays of flat objects** (SCHEMA only);
- **no dictionaries / maps**, **no `null`**, **no top-level arrays** (an array must always be a
  named field of an object);
- UTF-8 encoded, **with no trailing NUL** — the datagram length is the exact JSON byte length.

Receivers MUST tolerate missing fields (treat as the type's default) and MUST ignore unknown
fields. Defensively, the Unity side applies `.TrimEnd('\0')` before parsing, because
`JsonUtility` throws on a trailing NUL if a firmware ever transmits its terminator by mistake.

---

### 6.1 ANNOUNCE (`0x01`) — implemented in **M1**

Broadcast by the device every `ANNOUNCE_INTERVAL_MS` (1000 ms) to
`<subnet-broadcast>:47600`, in **both** the IDLE and the CLAIMED state.

- Header: `msgType = 0x01`, `sessionId = 0`, `flags = JSON (0x02)`, `seq = controlSeq++`.
- Unreliable. No ACK. **Receivers make no discard decision based on `seq`** (§4.1).

```json
{"deviceId":"A4:CF:12:34:56:78","role":"steering_wheel","status":"idle","protocol":1,"fw":"0.1.0","name":"Wheel-01","uptimeMs":123456,"owner":"","sessionId":0}
```

| Field | Type | Description |
|---|---|---|
| `deviceId` | string | STA MAC address, **uppercase hex, colon-separated** — `A4:CF:12:34:56:78`. Display / diagnostics only; it is **not** the matching key |
| `role` | string | The role name baked into the firmware. **The only matching identity.** `[a-z0-9_]`, ≤ 24 chars |
| `status` | string | `"idle"` or `"claimed"` (v1 has no other states) |
| `protocol` | int | Protocol version — 1 |
| `fw` | string | Firmware version, display only, ≤ 15 chars |
| `name` | string | Optional friendly name, ≤ 24 printable ASCII chars. Empty string = unset |
| `uptimeMs` | long | `millis()` on the device. A value lower than the previous one means the device rebooted |
| `owner` | string | While claimed: the owner's label (host / instance name). Empty string while idle |
| `sessionId` | int | While claimed: the current session ID (display only). 0 while idle |

The receiver takes the device's address from the **datagram's source IP** — never from the
payload (there is deliberately no address field).

Discovery state on the Unity side:

- A device that has not been heard from for more than `DISCOVERY_OFFLINE_MS` (3000 ms, ≈ 3
  missed announcements) is marked **offline**.
- A device that has not been heard from for more than `DISCOVERY_FORGET_MS` (60000 ms) is removed
  from the list entirely.

> Discovery has **no side effects**. Seeing a device never claims it, connects to it, or binds it
> to anything. Claiming is always an explicit manual user action.

---

### 6.2 CLAIM (`0x02`) — M2

Unity → device, unicast from Unity's **ephemeral session socket**, RELIABLE.

- Header: `sessionId = 0` (there is no session yet), `flags = JSON | RELIABLE (0x03)`.

```json
{"claimer":"PC-A","instance":"9f3c1ab2","protocol":1,"role":"steering_wheel"}
```

| Field | Type | Description |
|---|---|---|
| `claimer` | string | Human-readable label of the claiming host / editor instance |
| `instance` | string | 8-hex-char instance GUID prefix; disambiguates two editors on one host |
| `protocol` | int | 1 |
| `role` | string | The role the claimer expects. The device rejects the claim if it does not match its own role |

Device behavior:

- **idle and role matches** → generate a random non-zero `uint16` session ID, reply
  **ACK** (`ackType:2`) with that session ID in the JSON, switch to CLAIMED, flip the ANNOUNCE
  `status`/`owner`/`sessionId` fields, and (M3) proactively send SCHEMA.
- **already claimed by someone else** → reply **BUSY**.
- **role mismatch** → reply ACK with `ok:false` and a `msg` explaining the mismatch.

All replies go back to the **source endpoint** of the CLAIM (§2.2).

---

### 6.3 ACK (`0x03`) — M2

Either direction, unicast, never RELIABLE.

```json
{"ackType":2,"ackSeq":17,"ok":true,"sessionId":41234,"msg":""}
```

| Field | Type | Description |
|---|---|---|
| `ackType` | int | The `msgType` of the message being acknowledged |
| `ackSeq` | int | The `seq` of the message being acknowledged |
| `ok` | bool | Whether the acknowledged request succeeded |
| `sessionId` | int | **Only meaningful in a CLAIM-ACK**: the newly created session ID. 0 otherwise |
| `msg` | string | Optional human-readable detail (error text). Empty string when there is nothing to say |

**Header rule:** an ACK for a CLAIM has header `sessionId = 0` — the new session ID travels in
the JSON `sessionId` field only. An ACK for an in-session message carries that session's ID in the
header and it is validated (§4.2).

---

### 6.4 BUSY (`0x04`) — M2

Device → Unity, unicast to the CLAIM's source endpoint, not RELIABLE.

- **Header `sessionId` is always 0.** If it carried the current owner's session ID, the claimer
  (whose own session is still 0) would drop it by the mismatch rule and the CLAIM would only ever
  time out.

```json
{"ackSeq":17,"owner":"PC-A","reason":"claimed"}
```

| Field | Type | Description |
|---|---|---|
| `ackSeq` | int | The `seq` of the CLAIM being rejected |
| `owner` | string | Label of the current owner, for the UI ("claimed by PC-A") |
| `reason` | string | `"claimed"` in v1. Reserved for future rejection reasons |

The current owner's session ID is deliberately **not** included.

---

### 6.5 RELEASE (`0x05`) — M2

Unity → device, unicast, RELIABLE. This is a **session message**: the header carries the live
session ID and the device validates it (mismatch ⇒ drop).

```json
{"reason":"user"}
```

| Field | Type | Description |
|---|---|---|
| `reason` | string | `"user"` (explicit release), `"quit"` (editor/player shutting down), or `"timeout"` |

The device ACKs and returns to IDLE immediately; its next ANNOUNCE reports `status:"idle"`,
`owner:""`, `sessionId:0`.

---

### 6.6 SCHEMA (`0x06`) — M3

Device → Unity, unicast, RELIABLE. Sent by the device on its own initiative right after it has
ACKed a successful CLAIM. Session message: header carries the session ID and it is validated.
Unity replies with an ACK.

```json
{"deviceId":"A4:CF:12:34:56:78","role":"steering_wheel","schemaHash":"0x0AE8757C","inputs":[{"name":"angle","type":"f32","rate":60,"min":-1,"max":1,"unit":"norm"},{"name":"button","type":"bool","rate":60,"min":0,"max":0,"unit":""}],"outputs":[{"name":"led","type":"u8"}]}
```

| Field | Type | Description |
|---|---|---|
| `deviceId` | string | As in ANNOUNCE |
| `role` | string | As in ANNOUNCE |
| `schemaHash` | string | `"0x"` + 8 uppercase hex digits — the FNV-1a value defined in §7.3 |
| `inputs` | array of objects | Device → Unity fields, **in declaration order** |
| `outputs` | array of objects | Unity → device fields, **in declaration order** |

Input entry fields: `name` (string, ≤ 16 chars, `[A-Za-z0-9_]`), `type` (string, one of the §7.2
type names), `rate` (int, Hz, ≤ `INPUT_MAX_RATE_HZ`), `min` / `max` (float, display range only),
`unit` (string, display only).
Output entry fields: `name`, `type` (same constraints).

Size limits (§9): ≤ 32 inputs, ≤ 32 outputs — chosen so a SCHEMA always fits in a single 1200-byte
datagram. **v1 does not fragment SCHEMA.**

> **Note (added with M3):** the device sends SCHEMA unprompted **after every successful CLAIM
> ACK**, including the idempotent re-claim branch introduced in M2 (same endpoint, so no new
> session is created — but the peer may be an entirely new process, and must receive the schema
> again). v1 has **no** schema request message and **no** `schemaHash` field in ANNOUNCE, so
> there is no "skip the refetch when the hash matches" cache path: every claim yields a complete
> SCHEMA. If no ACK arrives after the 5 retransmits of §4.3 the device stops sending it but does
> **not** tear the session down; INPUT continues as normal, and the receiver discards those
> packets under the §7.1 schemaHash rule until it has a schema.
>
> This documents when an existing message is sent, and adds no field, timing constant or packing
> rule, so the §1 version-bump rule is not triggered.

---

### 6.7 HEARTBEAT (`0x08`) — M2

Both directions, unicast, unreliable, every `HEARTBEAT_INTERVAL_MS` (500 ms) while a session is
live. Session message: header carries the session ID and it is validated.

```json
{"t":123456,"seqAck":0}
```

| Field | Type | Description |
|---|---|---|
| `t` | long | Sender's local millisecond clock — for round-trip / drift diagnostics |
| `seqAck` | int | Highest data `seq` seen from the peer, or 0. Diagnostics only; it does not gate anything |

If no heartbeat (or any other session traffic) arrives for `SESSION_TIMEOUT_MS` (2500 ms), the
session is considered lost: the device returns to IDLE, Unity marks its session `lost`.

---

## 7. Data messages (binary)

INPUT (`0x10`, device → Unity, M3) and OUTPUT (`0x11`, Unity → device, M4) share one layout.
Both are **session messages** — the header carries the live session ID and it is validated
(§4.2) — and both are **unreliable**.

### 7.1 Payload layout

```
offset 0 : uint32 LE  schemaHash
offset 4 : field values, in schema declaration order, packed tightly with NO alignment padding
```

- **All values little-endian.** No padding, no alignment, no bit packing (v1).
- The receiver MUST compare the leading `schemaHash` against the hash of the schema it negotiated.
  **On mismatch, drop the packet.** This is what prevents field-offset corruption after someone
  reflashes the device with a changed schema mid-session.
- **Every data packet is a FULL update.** It MUST contain *every* field declared in the relevant
  direction of the schema. Partial / delta updates do not exist in v1 — for both INPUT and OUTPUT.
  This keeps the packing and unpacking logic a straight loop over the schema on both sides.
- Payload size is therefore fixed for a given schema:
  `4 + sum(sizeof(type) for each field)`, and the total datagram is `12 + that`.

> **Note (added with M3):** §6.6 declares an independent `rate` per input, while §7.1 requires
> every data packet to be a **full** update. Taken together there is only one self-consistent
> reading: **a device has a single INPUT stream, and its packet rate is the maximum of the `rate`
> values declared by all of its inputs**, capped by `INPUT_MAX_RATE_HZ` from §8 (all-zero means
> the device sends no INPUT at all). A per-field `rate` is therefore sampling/freshness metadata
> for that field, for a UI or monitor to display — not an independent transmission cadence. v1
> has no partial updates, so different fields cannot possibly use different send intervals.
> Accordingly, the "Per-field uplink rate ceiling" given for `INPUT_MAX_RATE_HZ` in the §8 table
> is **the upper bound on the `rate` value each field may declare**; for the actual packet rate,
> see this note.
>
> This clarifies the meaning of an existing field only. No field, timing constant or packing rule
> changes, so the §1 version-bump rule is not triggered.

### 7.2 Type codes

| Code | Name | Size | Encoding |
|---|---|---|---|
| 1 | `u8` | 1 | unsigned |
| 2 | `i8` | 1 | signed, two's complement |
| 3 | `u16` | 2 | unsigned LE |
| 4 | `i16` | 2 | signed LE |
| 5 | `u32` | 4 | unsigned LE |
| 6 | `i32` | 4 | signed LE |
| 7 | `f32` | 4 | IEEE-754 binary32 LE |
| 8 | `bool` | 1 | `0` = false, `1` = true (any non-zero reads as true) |

These numeric codes are authoritative and are shared by three places that MUST stay identical:
this table, the firmware enum `AltCtrlType` (`Firmware/AltCtrlLink/src/AltCtrlProtocol.h`), and
the C# enum `AltCtrlValueType`
(`Packages/com.altctrl.link/Runtime/Protocol/AltCtrlMsgType.cs`). They are also the `typeCode`
values used by the schema hash below.

### 7.3 `schemaHash` — canonical string and algorithm

**Canonical string.** Pure ASCII, **no whitespace anywhere**, **case sensitive**:

```
canonical   = role + "|" + inputsPart + "|" + outputsPart

inputsPart  = for each input, in addInput() declaration order:  name + ":" + typeCode
              joined with ","
outputsPart = for each output, in addOutput() declaration order: name + ":" + typeCode
              joined with ","
typeCode    = the decimal type code from §7.2 (u8=1, i8=2, u16=3, i16=4, u32=5, i32=6, f32=7, bool=8)

An empty list yields an empty part; the "|" separators are always present.
```

**Only `role`, field names, field types, and declaration order participate.**
`rate`, `min`, `max`, and `unit` are **excluded on purpose** — otherwise tweaking a display range
would invalidate the hash and tear down a live session.

**Algorithm — FNV-1a, 32-bit**, over the ASCII bytes of the canonical string:

```
hash = 0x811C9DC5                 // FNV offset basis
for each byte b in canonical:
    hash ^= b
    hash *= 0x01000193            // FNV prime; uint32, wrap around naturally
```

**Test vectors (both implementations MUST reproduce these exactly):**

| canonical string | expected hash |
|---|---|
| `steering_wheel\|angle:7,button:8\|led:1` | **`0x0AE8757C`** |
| `test_device\|\|` (role only, no fields) | **`0xC06C63E8`** |

The first corresponds to `role = "steering_wheel"`, inputs `angle(f32)`, `button(bool)`, output
`led(u8)`.

In the SCHEMA JSON the hash is transmitted as the string `"0x0AE8757C"`; in the INPUT/OUTPUT
binary payload it is the raw `uint32` little-endian value.

### 7.4 Loss semantics

- Data packets are **never retransmitted**.
- The receiver applies the data-domain monotonic rule (§4.1): accept only if
  `(int32)(seq - lastSeqForThisType) > 0`, otherwise drop. Late and reordered packets are
  discarded rather than applied out of order.
- The receiver always keeps only the **last valid value** per field. There is no queue, no
  interpolation, and no history at the protocol level.

> **Note (added with 0.5.1):** because only the last value survives, a receiver also reports how
> old it is. Unity marks a binding's INPUT **Stale** when no packet has been accepted for
> `max(4 / rate, 250 ms)`, where `rate` is the device's uplink rate (the note under §7.1); a
> healthy HEARTBEAT does not make stale INPUT fresh, and a schema with no inputs is exempt.
> Receiver-local, like §7.5: no wire change. The practical consequence for firmware is that the send loop must not
> stall for more than about four send periods.
>
> Since a value that starts and ends between two packets is never on the wire, an event that must
> not be missed has to be encoded so that the *latest* value still records it: a `bool` held until
> it has been sent at least once, or a cumulative integer counter whose difference between two
> reads is the number of events (exact across any number of lost packets, as long as fewer than
> half the type's range occur in between).

### 7.5 Send pacing (sender-side; not part of the wire format)

INPUT is periodic: the device sends at the schema's declared `rate`, and a lost packet is
corrected by the next one a few milliseconds later.

OUTPUT is **not** periodic — game code writes a value only when it changes — so the same loss
would otherwise strand the device on a stale value indefinitely. A sender of OUTPUT therefore
**MUST**:

1. send when a value changes, rate-capped (Unity uses 60 Hz, one packet per frame — writing the
   same value repeatedly costs nothing); **and**
2. resend the current state every ≤ 250 ms even when nothing changed.

Rule 2 is not an optimisation: it is what makes an unacknowledged downlink self-correcting. A
receiver needs no matching rule — a resend of an unchanged state is an ordinary OUTPUT packet, it
simply carries the same values, and §4.1 handles it like any other.

Both numbers are **sender-local**, deliberately not in the §8 table: they are not negotiated, a
receiver cannot observe them except as timing, and changing them breaks nothing on the wire.

---

## 8. Timing constants

> **Changing this table REQUIRES making the identical change in
> `Firmware/AltCtrlLink/src/AltCtrlProtocol.h` and
> `Packages/com.altctrl.link/Runtime/Protocol/AltCtrlProtocol.cs`.** These three locations are
> kept in sync manually; both constant files carry a comment pointing back here.

| Constant | Value | Purpose | Used from |
|---|---|---|---|
| `ANNOUNCE_INTERVAL_MS` | 1000 | Device broadcast interval (in both idle and claimed states) | M1 |
| `DISCOVERY_OFFLINE_MS` | 3000 | No announcement for this long ⇒ mark offline (≈ 3 missed) | M1 |
| `DISCOVERY_FORGET_MS` | 60000 | No announcement for this long ⇒ remove from the list | M1 |
| `HEARTBEAT_INTERVAL_MS` | 500 | Bidirectional in-session heartbeat | M2 |
| `SESSION_TIMEOUT_MS` | 2500 | No peer heartbeat for this long ⇒ release the session | M2 |
| `CONTROL_RETRY_MS` | 200 | Retransmit interval for RELIABLE control messages | M2 |
| `CONTROL_MAX_RETRIES` | 5 | Retransmit cap (≈ 1 s before giving up) | M2 |
| `CLAIM_TIMEOUT_MS` | 1500 | Unity-side overall CLAIM timeout | M2 |
| `INPUT_MAX_RATE_HZ` | 100 | Per-field uplink rate ceiling (default 60) | M3 |
| `WIFI_RETRY_MS` | 5000 | Device WiFi reconnect interval after a drop | M1 |

---

## 9. Limits

| Limit | Value | Rationale |
|---|---|---|
| Maximum datagram size (header + payload) | **1200 bytes** | Stays well under the 1500-byte Ethernet MTU minus IP/UDP headers, so no IP fragmentation. lwIP fragment reassembly on ESP32 is not dependable |
| Recommended control (JSON) payload size | ≤ 512 bytes | SCHEMA is the only control message that can approach the cap; the field/name limits below guarantee it fits |
| Max inputs per device | 32 | Keeps SCHEMA in one datagram |
| Max outputs per device | 32 | Same |

**Two distinct length groups — do not conflate them:**

| String | Max length | Charset | Firmware constant | Buffer size |
|---|---|---|---|---|
| Schema field name (input/output `name`) | **16** | `[A-Za-z0-9_]` | `ALTCTRL_MAX_NAME_LEN` | 17 |
| `role` | **24** | `[a-z0-9_]` | `ALTCTRL_MAX_ROLE_LEN` | 25 |
| Device friendly `name` | **24** | printable ASCII | `ALTCTRL_MAX_LABEL_LEN` | 25 |
| Firmware version `fw` | **15** | printable ASCII | `ALTCTRL_MAX_FW_LEN` | 16 |
| `deviceId` (`AA:BB:CC:DD:EE:FF`) | **17** | hex + `:` | `ALTCTRL_MAX_DEVICEID_LEN` | 18 |

**Every C/C++ buffer for these strings is declared as `limit + 1`** (room for the NUL). All setters
truncate over-long input rather than overflowing.

**JsonUtility compatibility constraints** (repeated from §6.0 because they are a hard protocol
limit, not a style preference): flat objects only, arrays only as named object fields, no
dictionaries, no `null`, no top-level arrays, no trailing NUL on the wire, and receivers apply
`.TrimEnd('\0')` defensively before parsing.

---

## 10. Failure modes / state machines

### 10.1 Device

```
        power on
           |
           v
      +----------+   WiFi connected      +--------+
      | WIFI_DOWN| --------------------> |  IDLE  |
      +----------+                       +--------+
           ^                              |      ^
           |  WiFi lost                   |      |
           |  (retry every WIFI_RETRY_MS) |      |  RELEASE received (ACK, then idle)
           |                     CLAIM ok |      |  session timeout (2500 ms, no peer heartbeat)
           |                              v      |
           |                          +-----------+
           +------------------------- |  CLAIMED  |
                     WiFi lost        +-----------+

WIFI_DOWN : no packets sent or received; reconnect attempted every WIFI_RETRY_MS.
IDLE      : broadcasts ANNOUNCE (status "idle") every 1 s; answers CLAIM.
CLAIMED   : broadcasts ANNOUNCE (status "claimed", owner, sessionId) every 1 s;
            exchanges HEARTBEAT; sends SCHEMA once, then INPUT; accepts OUTPUT;
            answers a CLAIM from anyone else with BUSY.
```

Losing WiFi from CLAIMED drops the session — the peer will notice via its own session timeout.

### 10.2 Unity — device presence (independent of sessions)

```
 (unseen) --ANNOUNCE--> [ online ] --no ANNOUNCE for 3 s--> [ offline ]
                            ^                                    |
                            +------------ANNOUNCE----------------+
                                                                 |
                                        no ANNOUNCE for 60 s     v
                                                            (removed)
```

### 10.3 Unity — session state (M2+)

```
 none --user clicks Claim--> claiming --ACK ok--> claimed --user clicks Release--> none
   ^                            |                   |
   |                            | BUSY, ACK ok:false, or CLAIM_TIMEOUT_MS elapsed
   |                            v                   |
   +---------------------------none                 | no device heartbeat for SESSION_TIMEOUT_MS
                                                    v
                                                  lost --(user may re-claim)--> claiming
```

`claiming` is only ever entered by an **explicit user action**. Nothing in the discovery or
presence layer may trigger it.

---

## 11. Reserved / v2 ideas

Everything in this section is **not implemented — do not rely on it.** It is recorded so that the
reserved msgType and flag ranges are not accidentally reused.

- **SCHEMA fragmentation** — for devices exceeding the 32-field / single-datagram limit. Would use
  a reserved control type plus fragment index/count fields.
- **Bit packing for `bool` fields** — 8 booleans per byte in INPUT/OUTPUT payloads. Requires a
  version bump because it changes the packing rules of §7.1.
- **Probe / echo message (`0x09`)** — an explicit "are you there, what is your RTT" round trip,
  useful for diagnostics without claiming a device.
- **Error message type** — a structured error/diagnostic packet instead of overloading ACK's
  `ok` + `msg`.
- **Multicast instead of broadcast** — an IPv4 multicast group would traverse some AP firmware
  that filters broadcast, at the cost of IGMP setup complexity.
- **Partial OUTPUT updates** — a field bitmask so a large output set can be updated sparsely.
- **Device-side authentication** — v1 has no authentication whatsoever; any host on the LAN can
  claim any device. Acceptable under the dedicated-router assumption; a shared secret would be a
  v2 addition.
