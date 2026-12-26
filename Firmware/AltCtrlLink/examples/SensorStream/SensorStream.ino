// SensorStream — the M3 + M4 acceptance sketch for AltCtrlLink.
//
// Everything BasicAnnounce does (ANNOUNCE / CLAIM / RELEASE / HEARTBEAT), plus the full data
// path: after a successful CLAIM the device sends its SCHEMA (reliable, retransmitted until
// Unity ACKs it), streams INPUT packets at 30 Hz, and drives an LED from the OUTPUT packets
// Unity sends back.
//
// Declared schema (this is the source of truth for the M3 acceptance run):
//     role    "test_device"
//     input   wave  f32   30 Hz   [-1 .. 1] "norm"    <- a slow sine, always moving
//     input   btn   bool  30 Hz                       <- the on-board BOOT button (GPIO0)
//     input   touch u16   30 Hz   [0 .. 100] "raw"    <- capacitive touch on T0 / GPIO4
//     output  led   u8                                <- PWM brightness on GPIO2 (M4)
//
// canonical string = test_device|wave:7,btn:8,touch:3|led:1
// INPUT payload    = 4 (schemaHash) + 4 + 1 + 2 = 11 bytes -> 23 bytes on the wire.
//
// Fill in WIFI_SSID / WIFI_PASS below, or drop a local secrets.h next to this sketch (it is
// gitignored — each sketch folder needs its own copy). Upload, then open the serial monitor at
// 115200 baud. Idle looks like:
//     [AltCtrl] ANNOUNCE -> 192.168.x.255:47600 (len=NNN)
//
// Assign this device to a slot in Unity's runtime AltCtrl panel (or run
// Tools/altctrl_input_probe.py --role test_device) and the monitor adds:
//     [AltCtrl] CLAIM from 192.168.x.y:54321 claimer="PC#1a2b3c4d" role ok -> session 41234
//     [AltCtrl] SCHEMA -> 192.168.x.y:54321 (len=..., hash=0x..., in=3 out=1)
//     [AltCtrl] SCHEMA acked (seq=...)
//     [AltCtrl] INPUT tx=150 seq=... rate=30Hz          (about one line every 5 s)
//     [sketch]  led = 128                               (whenever Unity changes it)
//
// Claiming is ALWAYS started by a human — a click in the Unity panel, or running the probe
// script. Nothing in this sketch, the library or the Unity package ever claims, re-claims or
// rebinds a device on its own.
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

// The BOOT button on virtually every ESP32 dev board. Reads LOW while held.
static const int BOOT_BUTTON_PIN = 0;

// The on-board LED on a DOIT ESP32 DevKit and most clones. If your board has none, the serial
// line printed on every change is enough to verify the downlink.
static const int LED_PIN = 2;

// LEDC moved to a pin-based API in arduino-esp32 3.x; 2.x still needs an explicit channel.
#if ESP_ARDUINO_VERSION_MAJOR >= 3
  #define LED_ATTACH()   ledcAttach(LED_PIN, 5000, 8)
  #define LED_WRITE(duty) ledcWrite(LED_PIN, (duty))
#else
  static const int LED_CHANNEL = 0;
  #define LED_ATTACH()   do { ledcSetup(LED_CHANNEL, 5000, 8); ledcAttachPin(LED_PIN, LED_CHANNEL); } while (0)
  #define LED_WRITE(duty) ledcWrite(LED_CHANNEL, (duty))
#endif

// Capacitive touch is not available on every ESP32 variant, and arduino-esp32 3.x removed the
// API for the ones that lack the peripheral. Compile the field out rather than break the build
// on another board — the schema still declares `touch`, it just stays 0.
#if defined(SOC_TOUCH_SENSOR_SUPPORTED) || defined(CONFIG_IDF_TARGET_ESP32)
  #define SENSORSTREAM_HAS_TOUCH 1
#else
  #define SENSORSTREAM_HAS_TOUCH 0
#endif

AltCtrlDevice device;

int iWave  = -1;
int iBtn   = -1;
int iTouch = -1;

// Called from device.update() whenever Unity sends a value that DIFFERS from the one we hold,
// and once per field on the first OUTPUT of each session. Runs on the loop task, so touching
// hardware here is fine — but it must return promptly, because nothing is draining the UDP
// receive queue while it runs.
void handleOutput(const char* name, const AltCtrlValue& value) {
  if (strcmp(name, "led") != 0) return;

  const int duty = value.asInt();          // declared u8, so this is already 0..255
  LED_WRITE(duty);

  // A game ramping the LED sends up to 60 changes a second; printing every one would make the
  // monitor unreadable. Throttle the log, never the LED itself.
  static uint32_t lastLogMs = 0;
  const uint32_t nowMs = millis();
  if (nowMs - lastLogMs >= 100u) {
    lastLogMs = nowMs;
    Serial.printf("[sketch]  led = %d\n", duty);
  }
}

void setup() {
  Serial.begin(115200);
  delay(300);

  pinMode(BOOT_BUTTON_PIN, INPUT_PULLUP);
  LED_ATTACH();
  LED_WRITE(0);

  device.setRole(ROLE);
  device.setName("Sensor-01");
  device.setFirmwareVersion("0.4.0");

  // Declaration ORDER is part of the wire format: it fixes both the canonical hash string
  // (PROTOCOL.md §7.3) and the byte offsets inside every INPUT packet (§7.1).
  iWave  = device.addInput("wave",  ALTCTRL_F32,  30, -1.0f, 1.0f, "norm");
  iBtn   = device.addInput("btn",   ALTCTRL_BOOL, 30,  0.0f, 1.0f, "");
  iTouch = device.addInput("touch", ALTCTRL_U16,  30,  0.0f, 100.0f, "raw");

  device.addOutput("led", ALTCTRL_U8);
  device.onOutput(handleOutput);

  Serial.printf("[sketch]  schemaHash = 0x%08X\n", (unsigned)device.schemaHash());

#if !SENSORSTREAM_HAS_TOUCH
  Serial.println("[sketch]  no touch peripheral on this chip; \"touch\" stays 0");
#endif

  if (!device.begin(WIFI_SSID, WIFI_PASS)) {
    Serial.println("[AltCtrl] WiFi connect failed, will keep retrying in update()");
  }
}

void loop() {
  // set() only writes the value cache. The library takes a full snapshot and sends it at the
  // declared rate (30 Hz here), so calling set() every loop cannot flood the network.
  const float phase = (float)(millis() % 2000u) / 2000.0f;      // 0..1 over 2 s
  device.set(iWave, sinf(phase * 6.2831853f));

  device.set(iBtn, digitalRead(BOOT_BUTTON_PIN) == LOW);

#if SENSORSTREAM_HAS_TOUCH
  // The absolute number is meaningless — it differs between chips and core versions. All that
  // matters for the demo is that it MOVES when you touch T0 / GPIO4 (or the header pin next to
  // it). Fold it into 0..100 so it fits the declared display range.
  uint32_t raw = (uint32_t)touchRead(T0);
  while (raw > 100u) raw /= 10u;
  device.set(iTouch, (int32_t)raw);
#endif

  device.update();   // non-blocking: WiFi retry + ANNOUNCE + sessions + SCHEMA + INPUT

  // Print only on the transition, never every loop.
  static bool wasClaimed = false;
  if (device.isClaimed() != wasClaimed) {
    wasClaimed = device.isClaimed();
    Serial.printf("[sketch]  claimed=%d session=%u\n", wasClaimed ? 1 : 0, device.sessionId());
  }

  delay(5);
}
