# AltCtrl Link

A lightweight, MIT-licensed toolkit for game students and developers building **alternative-controller games** with Unity and ESP32/Arduino.

You build a custom controller: a wheel, a lever, a box of switches, a thing with a crank. AltCtrl
Link is the part between it and your game. The board announces itself on the local network, Unity
lists every board it can hear, **you click Assign**, and values flow both ways. You read a button
with one line of C#, and light an LED with another.

```
   ESP32 (Arduino)                      LAN                        Unity
  ┌────────────────┐                                       ┌──────────────────┐
  │ AltCtrlDevice  │ ──── ANNOUNCE ────────broadcast────▶  │  device pool     │
  │                │                                       │                  │
  │  role          │ ◀─── CLAIM ──────── a human clicks ─── │  slot "wheel"    │
  │  inputs        │ ──── SCHEMA ──────────────────────▶    │  (exclusive)     │
  │  outputs       │                                       │                  │
  │                │ ──── INPUT ────── buttons, knobs ───▶  │  GetFloat(...)   │
  │                │ ◀─── OUTPUT ───── LEDs ─────────────── │  SetInt(...)     │
  └────────────────┘                                       └──────────────────┘
                              all UDP, one device port, 47600
```

Made by **Xiaoshuo Yao**. MIT licensed.

**Pick a path:** [no hardware yet](#try-it-without-hardware) ·
[I have an ESP32](#use-a-real-board) · [use it in my game](#use-it-in-your-own-game) ·
[it does not show up](#nothing-shows-up)

---

## What you need

| | |
|---|---|
| Unity | **2022.3 or newer**, any render pipeline |
| For the no-hardware path | **Python 3.8+**, nothing else to install |
| For the board path | An **ESP32** board, a **data** USB cable, and the Arduino IDE with the `esp32` core by Espressif (developed against core 3.2.0) |
| Network | A trusted local network with a 2.4 GHz WiFi connection for the ESP32; the computer can be on wired or 5 GHz on the same subnet. No internet needed |

The library needs an ESP32: it uses the ESP32 WiFi API, so classic AVR-based Arduino boards such as the Uno R3 or Nano will not work.
The example pin numbers are for a classic ESP32 DevKit. Other ESP32 variants have different pins.

Development and testing have been on Windows. macOS and Linux have not been verified.

---

## Try it without hardware

A Python script plays the part of the board. You can try this in an empty Unity project before buying or wiring any hardware.

1. **Get this repository** (*Code → Download ZIP*, or `git clone`).
2. **Add the package.** In Unity: *Window → Package Manager → + → Add package from disk…* and pick
   `Packages/com.altctrl.link/package.json` from the repository.
3. **Import the sample.** Select *AltCtrl Link* in the Package Manager, then *Samples → QuickStart →
   Import*. Open `QuickStart.unity` from `Assets/Samples/AltCtrl Link/<version>/QuickStart/`.
4. **Start the software device** in a terminal, from the repository folder:

   ```
   python Tools/altctrl_fake_device.py --role test_device
   ```

5. **Press Play.** The panel opens at the top-left. Under *QuickStart cube*, find the `Fake-01`
   row and click **Assign**. If Windows asks about the firewall, allow **Private networks**.

You should see the slot become **Ready**, the cube swing back and forth, and its colour switch
between green and white every two seconds (the fake device presses its own button). The terminal
prints `OUTPUT led = …` as Unity sends brightness values back.

Stuck on `claiming…`? Unity and the script share a UDP port on one computer, which usually works
but is not guaranteed. Run the script on a second computer on the same network instead; see
[`Tools/README.md`](Tools/README.md#-running-it-on-the-same-machine-as-unity).

---

## Use a real board

### 1. Install the Arduino library

In the Arduino IDE, install **esp32 by Espressif Systems** from the Boards Manager. Then do one of:

- copy the folder `Firmware/AltCtrlLink` into your Arduino `libraries` folder and restart the
  IDE, or
- use *Sketch → Include Library → Add .ZIP Library…* with an `AltCtrlLink-<version>.zip`
  ([how to build it](#build-the-packages)).

### 2. Flash the ButtonLed example

Open *File → Examples → AltCtrlLink → ButtonLed* and save a copy. It needs **no wiring** on a
typical ESP32 DevKit: it uses the on-board BOOT button (GPIO0) and the LED on GPIO2.

Copy `secrets.h.example` to `secrets.h` next to the sketch, enter your WiFi name and password, and
upload. The serial monitor at **115200** baud should print `[AltCtrl] WiFi up`, then one
`ANNOUNCE` line per second.

Optional parts:

| Part | Wiring |
|---|---|
| Your own button | One leg to a GPIO, the other to GND. Change `BUTTON_PIN` |
| Your own LED | GPIO → 220–330 Ω resistor → LED long leg; LED short leg → GND. Change `LED_PIN` |
| Knob (10 kΩ potentiometer) | Outer legs to 3V3 and GND, middle leg to GPIO34. Set `USE_KNOB` to `1` |

ESP32 pins are **3.3 V only**. Do not connect 5 V to a GPIO, and do not power motors from one.

### 3. Assign it in Unity

Use the same QuickStart scene as above. Stop the fake device first so you do not mix them up.
Press Play and click **Assign** on the `ButtonLed-01` row.

| Do this | Expect |
|---|---|
| Hold BOOT | The cube turns green and the LED goes to full brightness |
| Let go | The cube turns white and the LED fades up and down |
| Turn the knob, if fitted | The cube spins; the direction follows the knob |

Without a knob the cube stays still. That is normal.

---

## Use it in your own game

### The board

A complete sketch with one button and one LED:

```cpp
#include <AltCtrlDevice.h>

AltCtrlDevice device;

void handleOutput(const char* name, const AltCtrlValue& value) {
  if (strcmp(name, "led") == 0) analogWrite(2, value.asInt());
}

void setup() {
  Serial.begin(115200);
  pinMode(0, INPUT_PULLUP);

  device.setRole("jump_box");               // Unity matches on this exact text
  device.addInput("jump", ALTCTRL_BOOL);    // board -> Unity
  device.addOutput("led", ALTCTRL_U8);      // Unity -> board, 0..255
  device.onOutput(handleOutput);

  device.begin("YOUR_SSID", "YOUR_PASSWORD");
}

void loop() {
  device.set("jump", digitalRead(0) == LOW);
  device.update();                          // every loop; avoid long delay()s
  delay(5);
}
```

When you pass an integer to `set()`, cast it: `device.set("level", (int32_t)level)`. The function
has `float`, `int32_t` and `bool` versions, and a plain `int` can be ambiguous.

### Unity

A complete component. Save it as `JumpBox.cs` and put it on any GameObject:

```csharp
using AltCtrl.Link;
using UnityEngine;

public class JumpBox : MonoBehaviour
{
    void Start()
    {
        // slot id (your name for it), role (must match the sketch), label for the panel
        AltCtrlLink.DeclareSlot("player1", "jump_box", "Player 1 jump box");
        AltCtrlLink.ShowAssignPanel();
    }

    void Update()
    {
        bool jump = AltCtrlLink.GetBool("player1", "jump");   // false until assigned
        transform.localScale = Vector3.one * (jump ? 1.5f : 1f);

        AltCtrlLink.SetInt("player1", "led", jump ? 255 : 20);   // fine to call every frame
    }
}
```

That is the whole pattern: declare a slot, get inputs by name, set outputs by name. If no board is
assigned, reads return a default and writes do nothing, so the game still runs.

For two controllers of the same kind, flash the same role to both and declare two slots. To count
every press reliably, use `add()` on the board and `AltCtrlCounter` in Unity, because single packets
can be lost. Both are covered in the [Unity package README](Packages/com.altctrl.link/README.md).

For a build, turn on *Project Settings → Player → Run In Background*, or the game stops reading
values when its window loses focus.

---

## Assignment is always manual

Nothing is claimed, matched or reconnected automatically: not at startup, and not after a board
drops off the network. At a show you may have several identical boards and several computers, and
only a person in the room knows which belongs where.

- Press **Assign** each time you enter Play mode, and again after a board loses its connection.
- One board belongs to one Unity instance at a time. Anyone else who tries gets **BUSY** with the
  owner's name.
- Boards are matched by **role**, not by MAC address, so a spare board with the same role can
  replace a broken one.

---

## Network, firewall and security

**Use your own router or access point.** School, venue and guest WiFi often blocks devices from
seeing each other.

- The computer and the board must be on the **same subnet**. The ESP32 only supports **2.4 GHz**.
- AP isolation, client isolation and broadcast filtering must be **off** on the router.
- Windows must allow **Unity** to receive UDP on **Private networks**, and the network itself must
  be set to *Private*. Allow the app rather than only port 47600, because claimed devices reply to
  a second port that changes each time. A built game is a separate app and needs its own approval.
  Do not turn the firewall off.

**There is no login and no encryption.** Any device on the same network can see the values, claim
a free board, or pretend to be one. So:

- Do not forward port 47600 to the internet, and do not run this on a public network.
- Use a WiFi password you do not use elsewhere. It is stored in the board's flash, and anyone
  holding the board can read it.
- Keep `secrets.h` out of Git and out of anything you share. The `.gitignore` here covers it;
  your own project needs its own rule.
- Use it for games and low-voltage inputs and LEDs. Messages can be late or lost, and an output
  keeps its last value when the connection drops, unless your sketch resets it as `ButtonLed`
  does. Do not use it to control anything that could hurt someone or cause damage.

### Nothing shows up

1. Check the firewall prompt. If you dismissed it, there is no error, only silence.
2. Compare the IP address in the serial monitor with the list at the top of *Window → AltCtrl →
   Device Browser*. One of them must be on the same subnet. VPNs and virtual adapters (WSL,
   Hyper-V, Docker) are common causes of a mismatch.
3. Look under **Device pool** in the panel. A board listed there but not under your slot usually
   has a role that does not match exactly.
4. Check the router for AP or client isolation.

More: [Unity troubleshooting](Packages/com.altctrl.link/README.md#troubleshooting) ·
[board and network troubleshooting](Firmware/README.md)

---

## Installable packages

Use the matching versioned Unity tarball and Arduino ZIP from the release assets. The package can also be added from disk using the source checkout.

## Build the packages

```
python Tools/pack.py
```

This writes two files to `dist/`:

| File | Install with |
|---|---|
| `com.altctrl.link-<version>.tgz` | Unity: *Package Manager → + → Install package from tarball…* |
| `AltCtrlLink-<version>.zip` | Arduino IDE: *Sketch → Include Library → Add .ZIP Library…* |

`secrets.h` is left out, and the script checks both archives for it after writing them.
Maintainers: see [`RELEASE_CHECKLIST.md`](RELEASE_CHECKLIST.md).

---

## Documentation

| Document | Read it for |
|---|---|
| [Unity package README](Packages/com.altctrl.link/README.md) | Slots, reading and writing values, the panel, troubleshooting |
| [Arduino library README](Firmware/AltCtrlLink/README.md) | The `AltCtrlDevice` API, serial output, implementation notes |
| [`Firmware/README.md`](Firmware/README.md) | Board setup, PlatformIO, hardware acceptance tests, network troubleshooting |
| [`Tools/README.md`](Tools/README.md) | The Python test tools, and running the Unity tests outside Unity |
| [`PROTOCOL.md`](PROTOCOL.md) | The wire protocol: packet layout, messages, timing, state machines |

`The repository contains only the libraries, samples, tools and documentation. Import QuickStart into your own Unity project.

### How it works, briefly

- **UDP only.** No broker, no cloud, nothing else to install.
- **The board describes itself.** After a claim it sends its field names and types once. After
  that, values travel as packed binary: the three inputs of the `SensorStream` example make a
  23-byte datagram.
- **The latest value wins.** Control messages are acknowledged and retried. Data packets may be
  lost, and the next one replaces them.

---

## Status

Version **0.5.2** is a preview release candidate using protocol **v1**. Validated with 53 Unity EditMode tests, compilation of all ESP32 examples, and clean Unity 2022.3 package import. See [validation and limitations](RELEASE_NOTES.md).

| Part | State |
|---|---|
| Discovery, exclusive claims, schema, board → Unity values | Verified on hardware during development |
| Unity → board values (LEDs) | Implemented on both ends, with packing tests on the Unity side. **Acceptance run on hardware still outstanding** |
| `ButtonLed` example | Compiles for ESP32 core 3.2.0 (with and without the knob). **Not yet run on a board** |

Changes: [Unity package](Packages/com.altctrl.link/CHANGELOG.md) ·
[Arduino library](Firmware/AltCtrlLink/CHANGELOG.md)

## License

MIT, © 2026 Xiaoshuo Yao. See [`LICENSE`](LICENSE).
