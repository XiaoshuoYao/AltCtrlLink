// BasicAnnounce — the M1 + M2 acceptance sketch for AltCtrlLink.
//
// Connects to WiFi and broadcasts an ANNOUNCE packet once per second so the
// Unity "Device Browser" window (Window > AltCtrl > Device Browser) can see this
// device on the LAN, and answers CLAIM / RELEASE / HEARTBEAT so that window's
// Claim button can take an exclusive session on it. No data is exchanged yet.
//
// Fill in WIFI_SSID / WIFI_PASS below (or put them in a local secrets.h next to
// this sketch - it is gitignored), then upload and open the serial monitor
// at 115200 baud. You should see one line per second:
//     [AltCtrl] ANNOUNCE -> 192.168.x.255:47600 (len=NNN)
//
// Press Claim in the Device Browser and the monitor adds:
//     [AltCtrl] CLAIM from 192.168.x.y:54321 claimer="PC#1a2b3c4d" role ok -> session 41234
//     [sketch]  claimed=1 session=41234
// Press Release (or kill the editor and wait ~2.5 s) and it prints:
//     [AltCtrl] session ended (release) -> idle
//
// Claiming is ALWAYS started by a human clicking that button. Nothing in this
// sketch, the library or the Unity package ever claims, re-claims or rebinds a
// device on its own.
//
// This sketch stays the MINIMAL discovery + session regression case: it declares no
// fields, so it sends a schema with no inputs and streams nothing. For the data
// path (addInput / set() / the 30 Hz INPUT stream) see examples/SensorStream.
//
// See /PROTOCOL.md and Firmware/README.md for details and troubleshooting.

#include <AltCtrlDevice.h>

// ==== EDIT THESE ====
#if __has_include("secrets.h")
#include "secrets.h"                     // defines WIFI_SSID / WIFI_PASS
#else
const char* WIFI_SSID = "YOUR_SSID";
const char* WIFI_PASS = "YOUR_PASSWORD";
#endif
const char* ROLE      = "test_device";   // baked-in role; Unity matches on this
// ====================

AltCtrlDevice device;

void setup() {
  Serial.begin(115200);
  delay(300);

  device.setRole(ROLE);
  device.setName("Test-01");
  device.setFirmwareVersion("0.1.0");

  // No addInput() / addOutput() here on purpose; see examples/ButtonLed for those.

  if (!device.begin(WIFI_SSID, WIFI_PASS)) {
    Serial.println("[AltCtrl] WiFi connect failed, will keep retrying in update()");
  }
}

void loop() {
  device.update();   // non-blocking: WiFi retry + 1 Hz ANNOUNCE + session handling

  // Print only on the transition, never every loop.
  static bool wasClaimed = false;
  if (device.isClaimed() != wasClaimed) {
    wasClaimed = device.isClaimed();
    Serial.printf("[sketch]  claimed=%d session=%u\n", wasClaimed ? 1 : 0, device.sessionId());
  }

  delay(5);
}
