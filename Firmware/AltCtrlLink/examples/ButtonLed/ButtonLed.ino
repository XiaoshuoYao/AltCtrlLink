// ButtonLed — start here. One button, one LED, and an optional knob.
//
//     button (and knob) --INPUT--> Unity --OUTPUT--> LED
//
// Works with the Unity QuickStart sample as it is: hold the button and the cube turns green; the
// LED follows the brightness Unity sends. With a knob wired up, the knob spins the cube.
//
// WIRING (pins are for a classic ESP32 DevKit; other boards differ, so check your pinout)
//   Button : nothing to wire, this uses the on-board BOOT button (GPIO0).
//            Your own button: one leg to a GPIO, the other to GND. Change BUTTON_PIN.
//   LED    : nothing to wire if your board has an LED on GPIO2 (many do).
//            Your own LED: GPIO -> 220..330 ohm resistor -> LED long leg, LED short leg -> GND.
//   Knob   : optional. 10k potentiometer: outer legs to 3V3 and GND, middle leg to GPIO34.
//            Then set USE_KNOB to 1. Without a knob leave it at 0: an unconnected pin reads noise.
//
// ESP32 pins are 3.3 V only: never connect 5 V to a GPIO, and never power a motor from one.
//
// WIFI: copy secrets.h.example to secrets.h next to this sketch and fill it in (2.4 GHz network).
// Then upload, open the serial monitor at 115200, press Play in Unity and click Assign.

#include <AltCtrlDevice.h>

#if __has_include("secrets.h")
#include "secrets.h"                     // defines WIFI_SSID / WIFI_PASS
#else
const char* WIFI_SSID = "YOUR_SSID";
const char* WIFI_PASS = "YOUR_PASSWORD";
#endif

#define USE_KNOB 0                       // 1 = a potentiometer is wired to KNOB_PIN

static const int BUTTON_PIN = 0;
static const int LED_PIN    = 2;
static const int KNOB_PIN   = 34;        // must be an ADC1 pin (32-39); ADC2 conflicts with WiFi

AltCtrlDevice device;

// Runs inside device.update() when Unity sends a new value. Keep it short.
void handleOutput(const char* name, const AltCtrlValue& value) {
  if (strcmp(name, "led") == 0) {
    analogWrite(LED_PIN, value.asInt()); // declared u8, so always 0..255
  }
}

void setup() {
  Serial.begin(115200);
  pinMode(BUTTON_PIN, INPUT_PULLUP);     // reads LOW while pressed
  analogWrite(LED_PIN, 0);

  device.setRole("test_device");         // must match the role of the Unity slot exactly
  device.setName("ButtonLed-01");        // only a label, shown in the panel

  device.addInput("btn", ALTCTRL_BOOL, 30);                       // 30 packets per second
#if USE_KNOB
  device.addInput("knob", ALTCTRL_F32, 30, -1.0f, 1.0f, "turn");
#endif
  device.addOutput("led", ALTCTRL_U8);
  device.onOutput(handleOutput);

  device.begin(WIFI_SSID, WIFI_PASS);    // waits up to 20 s; update() keeps retrying after that
}

void loop() {
  device.set("btn", digitalRead(BUTTON_PIN) == LOW);

#if USE_KNOB
  float knob = analogRead(KNOB_PIN) / 4095.0f * 2.0f - 1.0f;      // 0..4095 -> -1..1
  if (fabsf(knob) < 0.08f) knob = 0.0f;                           // dead zone: centre = stop
  device.set("knob", knob);
#endif

  device.update();                       // call this every loop, and avoid long delay()s

  // Outputs keep their last value when Unity goes away, so switch the LED off ourselves.
  static bool wasClaimed = false;
  const bool claimed = device.isClaimed();
  if (wasClaimed && !claimed) analogWrite(LED_PIN, 0);
  wasClaimed = claimed;

  delay(5);
}
