# Firmware — AltCtrl Link (ESP32)

This folder lives **outside `Assets/`**, so Unity never imports it and never generates `.meta`
files for it.

```
Firmware/
├── README.md              <- you are here
└── AltCtrlLink/           <- a standard Arduino library (also PlatformIO-compatible)
    ├── library.properties     Arduino library manifest
    ├── library.json           PlatformIO library manifest
    ├── keywords.txt           Arduino IDE syntax colouring
    ├── README.md              library API reference
    ├── LICENSE                MIT
    ├── src/
    │   ├── AltCtrlProtocol.h  constants / enums / 12-byte header pack+parse (header-only)
    │   ├── AltCtrlJson.h      flat-object JSON value extractor (header-only, no dependency)
    │   ├── AltCtrlDevice.h    the full v1 public API surface
    │   └── AltCtrlDevice.cpp
    └── examples/
        ├── ButtonLed/             start here: a button, an LED, an optional knob
        │   ├── ButtonLed.ino
        │   └── secrets.h.example
        ├── BasicAnnounce/         minimal discovery + session sketch: connect, announce, accept claims
        │   ├── BasicAnnounce.ino
        │   └── secrets.h.example   copy to secrets.h and fill in (gitignored, never shipped)
        └── SensorStream/          full round trip: 3 inputs @30 Hz + an led output on GPIO2
            ├── SensorStream.ino
            └── secrets.h.example
```

> Each example folder needs **its own** `secrets.h`: copy `secrets.h.example` next to the sketch,
> rename it and fill it in. Those files are gitignored per folder and are excluded from the
> distributed ZIP, so WiFi credentials never ship. The sketches also compile without one — they
> fall back to the placeholder constants at the top.

The wire protocol is specified in [`../PROTOCOL.md`](../PROTOCOL.md), and the library's own API
reference is [`AltCtrlLink/README.md`](AltCtrlLink/README.md). Protocol v1 is implemented in full:
1 Hz ANNOUNCE broadcast, manual CLAIM / ACK / BUSY / RELEASE / HEARTBEAT sessions, SCHEMA
negotiation, the INPUT uplink and the OUTPUT downlink. The downlink's acceptance run on hardware
(below) is still outstanding.

If you only want to get a controller working, follow *Use a real board* in the
[project README](../README.md). The acceptance sections below are for checking the library itself.

---

## Board setup

- Arduino IDE → **Boards Manager** → install **`esp32` by Espressif Systems**.
- **Tools → Board**: `ESP32 Dev Module` (or whatever your actual board is).
- **Tools → Port**: your device's COM port.
- Serial monitor baud: **115200**.

---

## Using the library from the Arduino IDE

To just use the library, take Option B or install the ZIP built by `Tools/pack.py`. Option A is for
people who edit the library itself.

### Option A — symlink (no duplicate copy to keep in sync)

Replace `C:\path\to\repo` with the folder you cloned into. Run **cmd.exe as Administrator** (or enable Windows Developer Mode, which allows symlinks without
elevation):

```
mklink /D "%USERPROFILE%\Documents\Arduino\libraries\AltCtrlLink" "C:\path\to\repo\Firmware\AltCtrlLink"
```

### Option B — copy (no admin rights needed)

Copy the whole `Firmware\AltCtrlLink` folder into `%USERPROFILE%\Documents\Arduino\libraries\`.

> **Caveat:** with the copy approach you now have two divergent copies. **Every time you edit the
> library in this repository you must copy it over again**, otherwise you will be flashing stale
> code and debugging a ghost.

Either way: restart the Arduino IDE. The examples then appear under
**File → Examples → AltCtrlLink**.

---

## Using the library from PlatformIO

In your own PlatformIO project's `platformio.ini`:

```ini
[env:esp32dev]
platform = espressif32
board = esp32dev
framework = arduino
monitor_speed = 115200
lib_extra_dirs = C:/path/to/repo/Firmware
```

Or, to depend on the library directly:

```ini
lib_deps = symlink://../../Firmware/AltCtrlLink
```

---

## Flash & verify

1. Open **File → Examples → AltCtrlLink → BasicAnnounce**.
2. Copy `secrets.h.example` to `secrets.h` next to the sketch and fill in your WiFi name and
   password. Avoid typing them into the `.ino`, where they are easy to commit by accident.
3. Upload, then open the serial monitor at **115200**.
4. You should see a banner followed by one line per second:
   ```
   [AltCtrl] deviceId : A4:CF:12:34:56:78
   [AltCtrl] WiFi up  : 192.168.1.42  mask 255.255.255.0  broadcast 192.168.1.255
   [AltCtrl] UDP bound on port 47600, announcing every 1000 ms
   [AltCtrl] ANNOUNCE -> 192.168.1.255:47600 (len=171)
   [AltCtrl] ANNOUNCE -> 192.168.1.255:47600 (len=171)
   ```

Note the device's IP — you will need it to confirm that your PC is on the same subnet.

---

## Acceptance — discovery

1. **Flash `BasicAnnounce`.** The serial monitor prints one `ANNOUNCE -> ...` line per second.
2. **Open the Unity Device Browser** (`Window -> AltCtrl -> Device Browser`; no need to enter Play
   mode). Within a few seconds a row appears. Check that **Role**, **DeviceId** and **IP** match
   what the serial monitor printed, and that **Last seen** oscillates between roughly 0 s and
   1.5 s.
3. **Unplug the ESP32.** After about 3 seconds the row greys out and is marked *offline*. Plug it
   back in: it returns to online within 1-2 seconds.
   > **Keep the Unity window in the foreground during this test.** When the editor loses focus,
   > `EditorApplication.update` is throttled and the offline decision lags by several seconds --
   > which looks like a failure but is not one.
4. **Multi-listener check** -- proves the discovery socket really does share port 47600, which is
   what lets several Unity instances on one machine each see every device. Pick either variant:

   **(a) Formal check -- two Unity editors.** You cannot open *this* project twice (Unity blocks it
   via `Temp/UnityLockfile` with "opened in another Unity instance"). Instead create a **new empty
   Unity project** (2022.3 or newer), then either:
   - Package Manager -> **`+` -> Add package from disk...** -> select
     this repository's `Packages/com.altctrl.link/package.json`, or
   - add to that project's `Packages/manifest.json`:
     ```json
     "com.altctrl.link": "file:C:/path/to/repo/Packages/com.altctrl.link"
     ```

   Open the Device Browser in **both** editors at once. The same device must be visible in both,
   with **Last seen** ticking in both.

   **(b) Quick self-check -- a second listener from Python.** With the main project's Device
   Browser still open and running:

   ```
   python Tools/altctrl_session_probe.py listen
   ```

   It prints 5 ANNOUNCE payloads **while** Unity's `Received` counter keeps climbing -- both
   listeners received the same broadcasts. It exits non-zero, with the reason, if the port cannot
   be shared or nothing arrives within 5 seconds.

   > The first run may itself raise a Windows Firewall prompt -- allow it on **Private networks**.

---

## Acceptance — claim sessions

Both checks impersonate a *second* claimer from an ephemeral port, which is exactly what makes the
device treat them as another instance. They can therefore be run while your Unity Device Browser
is open. Each prints PASS or FAIL and exits 0 or 1.

### (a) Dedup — **must be run against an IDLE device**

Release the device in Unity first, or run this before claiming it at all. The test cannot work on
a claimed device: the BUSY branch deliberately records nothing in the dedup table, so a retransmit
just produces another BUSY and `duplicate` is never printed.

```
python Tools/altctrl_session_probe.py dedup --ip 192.168.1.42 --role test_device
```

It sends a CLAIM with `seq=7`, then re-sends the *same* seq with the `RETRANSMIT` flag, and hands
the device back with a RELEASE when it is done.

**Pass criteria:** both replies are `type=0x03` (ACK) and the second carries an **identical**
`sessionId`. The device's serial monitor prints
`duplicate 0x02 seq=7 ... re-ACK only (session unchanged)` for the second one — not another
`CLAIM from ...`.

### (b) BUSY — run this against a device your Unity **has** claimed

If part (a) left the device claimed by the probe, wait up to 2.5 s for it to free itself before
claiming from Unity.

```
python Tools/altctrl_session_probe.py busy --ip 192.168.1.42 --role test_device
```

**Pass criteria:** `type=0x04`, `hdrSession=0` (PROTOCOL.md §6.4 requires it), the JSON `owner` is
your Unity label and `reason` is `claimed` — and your Unity session is completely unaffected, its
Session column still reading `claimed #<id>`.

---

## Acceptance — schema and data stream

```
# Verify the firmware WITHOUT opening Unity: claim it, print the schema, decode every field,
# check length / hash / seq, report the measured rate, then release.
python Tools/altctrl_input_probe.py --role test_device

# Park the session for 60 s, so pressing Assign in Unity produces a real BUSY.
python Tools/altctrl_input_probe.py --role test_device --hold 60
```

Pass criteria for the probe: the schema table lists `wave f32 30Hz`, `btn bool`, `touch u16` and
the output `led u8`; the recomputed hash says `MATCH`; and the summary reads
`measured ~30 Hz` (±15%), `out-of-order 0`, `bad length 0`, `bad hash 0`.

If it stops at "no SCHEMA within 3 s", look at the device's serial monitor: `SCHEMA -> ...`
followed by `SCHEMA not acknowledged` means the script never answered (a script bug); no `SCHEMA`
line at all means the firmware never sent it.

`Tools/altctrl_fake_device.py` goes the other way — it is a software device, for exercising the
Unity side (including fault injection) with no hardware at all.

## Acceptance — the downlink

**Status: not yet run on hardware.** Record the result in
[`RELEASE_CHECKLIST.md`](../RELEASE_CHECKLIST.md) before claiming otherwise.

Flash `SensorStream`, import the Unity **QuickStart** sample, press Play and Assign.

**Pass criteria:** the board's LED breathes on a 2-second ramp, and snaps to full brightness while
the BOOT button is held — one gesture covering `button -> INPUT -> Unity -> OUTPUT -> LED`. The
panel's `↓n sent` counter advances, and the device's serial monitor shows `OUTPUT stream open`
followed by throttled `led = <n>` lines.

Hold BOOT steady for 5 seconds and watch the counter: with the value unchanged it must still
advance by roughly 20, not 300 — that is the 250 ms keepalive of PROTOCOL.md §7.5, which is what
makes an unacknowledged downlink self-correcting after a lost packet.

---


## Troubleshooting — "Unity sees nothing"

Work down this list in order; the first three items cover the overwhelming majority of cases.

1. **Multiple network adapters — the single most common root cause.** Hyper-V / WSL / VMware /
   Docker virtual adapters, VPN adapters, or Ethernet and Wi-Fi both active. The Device Browser's
   top bar lists **all local IPv4 addresses**; confirm that **one of them is on the same subnet**
   as the IP the ESP32 printed on serial. If none is, the broadcast physically cannot reach Unity.
2. **Windows Firewall.** The first time Unity binds UDP 47600 a firewall prompt appears — you
   **must** tick **Private networks**. If you accidentally dismissed or cancelled it, the symptom
   is total silence with no error at all. Check via
   *Control Panel → Windows Defender Firewall → Allow an app…* and look for **Unity Editor**, or
   run `Get-NetFirewallRule -DisplayName '*Unity*'` in PowerShell.
3. **PC and device must be on the same subnet.** Compare the ESP32's serial-printed IP with the
   Device Browser's local IPv4 list.
4. **Router AP isolation / client isolation / multicast-broadcast filtering must be OFF.** Any of
   these silently kills broadcast traffic between clients.
5. **ESP32 is 2.4 GHz only.** It cannot join a 5 GHz network. If your router publishes one SSID on
   both bands, that is usually fine — unless the router also does band isolation, in which case
   the broadcast will not cross.
6. **Broadcast address flavour.** The firmware uses subnet-directed broadcast (`192.168.x.255`) by
   default. A few APs and NIC drivers drop that but pass the limited broadcast address instead. To
   switch, define `ALTCTRL_USE_LIMITED_BROADCAST` before including the library (Arduino IDE: add
   `#define ALTCTRL_USE_LIMITED_BROADCAST` is *not* enough because it must reach the .cpp —
   in PlatformIO use `build_flags = -DALTCTRL_USE_LIMITED_BROADCAST`; in the Arduino IDE edit
   `AltCtrlDevice.cpp` and add the `#define` above the include, or add it to `AltCtrlProtocol.h`).
   Then the device broadcasts to `255.255.255.255` instead.
7. **Testing the ~3 s offline decision:** keep the Unity window in the foreground (see step 3 of
   the acceptance script).
8. **Port already in use.** If some other tool already holds UDP 47600 *without* `SO_REUSEADDR`,
   the Device Browser shows a red status light and the error text. Check with
   `Get-NetUDPEndpoint -LocalPort 47600`.

## Troubleshooting — claiming

9. **"BUSY — claimed by …" right after restarting Unity.** Expected, not a bug. Unity's session
   socket uses an **ephemeral** port, so a restarted editor is a different endpoint as far as the
   device is concerned, and the device still considers the previous owner present until its
   2500 ms heartbeat timeout expires. Wait about 3 seconds and press Claim again.
10. **"no reply after 5 retries" although the device is listed.** Discovery and sessions use
    *different* local ports: broadcasts arrive on 47600, but CLAIM / RELEASE / HEARTBEAT go out
    from an ephemeral port and the device replies to it. A Windows Firewall **Block** rule for
    Unity.exe (a stale Public-profile entry is the classic case) stops exactly that traffic while
    discovery keeps working. Open `wf.msc`, find the inbound rules for Unity.exe, and make sure
    none of them is a Block.
11. **The session drops whenever you edit a script.** Expected: sessions do not survive a domain
    reload. Unity sends RELEASE first, so the device returns to idle immediately; claim again.
12. **The serial monitor never prints `duplicate …`.** You are almost certainly running the dedup
    script against a device that is already claimed — see the note in the dedup acceptance check.

## Troubleshooting — schema and data

13. **The serial monitor prints `SCHEMA not acknowledged after 5 retries`.** The device sent its
    schema and got no ACK within ~1.2 s. The session is NOT dropped and INPUT keeps flowing, but
    the receiver discards it (it cannot know the field layout), so a Unity slot falls back to
    vacant after 3 s with "device never sent a schema". Causes, in order of likelihood: the
    receiver is not answering (an old Unity package, or a script of your own that forgets to ACK);
    or the reply path is blocked — the ACK goes back to the CLAIM's **ephemeral** source port, so
    a firewall rule that permits 47600 but not that port produces exactly this.
14. **Unity says `schema hash mismatch: device says 0x…, this package computes 0x… (canonical: …)`.**
    The two ends disagree about the schema itself, and the message tells you exactly how: compare
    the printed canonical string with your `addInput` / `addOutput` order. Almost always the
    firmware and the Unity package were built from different commits — reflash and reimport both.
15. **The measured rate is well below the declared one.** The stream rate is `max(rate)` over the
    declared inputs, capped at 100 Hz, and the tick lives in `update()`. A long `delay()` in
    `loop()`, a blocking sensor read, or heavy `Serial.print` traffic will hold it back — the
    catch-up scheduler keeps the average right, but it re-aligns rather than bursting after a
    stall longer than four periods. Judge it to ±15%. On the receiving side, a growing drop count
    with steady values is correct behaviour: late and reordered packets are discarded by seq.
