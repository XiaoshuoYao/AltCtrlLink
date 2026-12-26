# QuickStart

The smallest scene that uses both directions:

```
button (and knob) ──INPUT──▶ Unity ──OUTPUT──▶ LED
```

## What you need

One device with the role `test_device`. Any of these works with the scene unchanged:

| Device | Where it is | Inputs |
|---|---|---|
| **ButtonLed** sketch (start here with a board) | AltCtrlLink Arduino library, *File → Examples* | `btn`, optional `knob` |
| **SensorStream** sketch | same | `wave`, `btn`, `touch` |
| **Software device** (no hardware) | `Tools/altctrl_fake_device.py` in the project repository | `wave`, `btn`, `touch` |

All three accept the output `led`. The Arduino library and the tools are in the
[project repository](https://github.com/XiaoshuoYao/ArduinoUnity), not in this Unity package.

The device and this computer must be on the same network. Internet is not required.

## Run it

1. Open `QuickStart.unity`.
2. Start the device. For the software one:
   `python Tools/altctrl_fake_device.py --role test_device`
3. Press **Play**. The panel is already open; the **AltCtrl** button at the top-left hides and
   shows it. Drag it by its title bar if it covers the cube.
4. Under **QuickStart cube**, click **Assign** on your device's row. The slot goes `claiming…` →
   `waiting for schema…` → **Ready**.

| Device | Expect |
|---|---|
| ButtonLed | Holding **BOOT** turns the cube green and the LED full on. Otherwise the LED fades up and down. The cube spins only if a knob is fitted |
| SensorStream | As above, and the cube swings by itself: `wave` is a generated sine, not a sensor. Touching GPIO4 changes the `touch` number |
| Software device | The cube swings and changes colour every two seconds. The terminal prints `OUTPUT led = …` |

You have to press Assign each time you enter Play mode. Nothing is claimed automatically.

## Nothing shows up

In order of how often it is the cause:

1. **Windows firewall.** Unity needs to receive UDP. Windows asks once, on the first Play; if you
   dismissed it, allow the Unity Editor for **Private networks** in Windows Defender Firewall.
2. **Different networks.** The board prints its IP over serial at 115200. It must share a subnet
   with this computer. The ESP32 only supports 2.4 GHz WiFi.
3. **The router drops broadcast.** Common on guest networks and with "AP isolation" or "client
   isolation". Turn that off, or use your own router.
4. **The board is not on WiFi.** Look for `[AltCtrl] WiFi up` in the serial monitor.

If the device is listed under **Device pool** but not under the slot, its role does not match or it
uses another protocol version. The pool shows the reason.

If the software device is listed but Assign stops at `claiming…`, run the script on a second
computer. Unity and the script share a UDP port when they run on the same one.

## Reading the code

[`AltCtrlQuickStart.cs`](AltCtrlQuickStart.cs) is written to be read. Every AltCtrl call it makes
is one you would make in real game code:

- `AltCtrlLink.DeclareSlot(id, role, label)` — say what the game needs. Creates no connection.
- `AltCtrlLink.ShowAssignPanel()` — show the panel where a person presses Assign.
- `AltCtrlLink.GetFloat/GetInt/GetBool(slotId, field, fallback)` — read a value. Returns the
  fallback while nothing is assigned or if the device has no such field, so no null checks are
  needed.
- `binding.ValuesChanged` — fires once per accepted packet. Packets can be lost; to count every
  press, send a running total from the board and read it with `AltCtrlCounter`.
- `AltCtrlLink.SetFloat/SetInt/SetBool(slotId, field, value)` — write an output. Safe to call every
  frame.

## If the scene will not open

The scene is saved with **Unity 2022.3**, the oldest supported version, so newer editors upgrade
it when they open it. You can also do without it: create an empty GameObject in any scene and add
the `AltCtrlQuickStart` component. It builds its own cube.
