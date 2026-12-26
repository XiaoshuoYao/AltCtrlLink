#include "AltCtrlDevice.h"

#include <stdarg.h>
#include <esp_mac.h>
#include <esp_random.h>   // esp_random(): hardware RNG for the session id (PROTOCOL.md §4.2)

// ---------------------------------------------------------------------------
// AltCtrlValue
// ---------------------------------------------------------------------------

float AltCtrlValue::asFloat() const {
  switch (type) {
    case ALTCTRL_F32:  return f;
    case ALTCTRL_BOOL: return b ? 1.0f : 0.0f;
    case ALTCTRL_U8:
    case ALTCTRL_U16:
    case ALTCTRL_U32:  return (float)u;
    default:           return (float)i;
  }
}

int32_t AltCtrlValue::asInt() const {
  switch (type) {
    case ALTCTRL_F32:  return (int32_t)f;
    case ALTCTRL_BOOL: return b ? 1 : 0;
    case ALTCTRL_U8:
    case ALTCTRL_U16:
    case ALTCTRL_U32:  return (int32_t)u;
    default:           return i;
  }
}

bool AltCtrlValue::asBool() const {
  switch (type) {
    case ALTCTRL_F32:  return f != 0.0f;
    case ALTCTRL_BOOL: return b;
    case ALTCTRL_U8:
    case ALTCTRL_U16:
    case ALTCTRL_U32:  return u != 0u;
    default:           return i != 0;
  }
}

// ---------------------------------------------------------------------------
// helpers
// ---------------------------------------------------------------------------

static bool altctrlIsValidFieldName(const char* name) {
  if (name == NULL || name[0] == '\0') return false;
  size_t len = strlen(name);
  if (len > ALTCTRL_MAX_NAME_LEN) return false;
  for (size_t i = 0; i < len; ++i) {
    const char c = name[i];
    const bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') || (c == '_');
    if (!ok) return false;
  }
  return true;
}

// Copies src into dst, truncating (never overflowing) and always NUL-terminating.
// The truncation warning deliberately does NOT echo the value: this is also used
// for the WiFi passphrase.
void AltCtrlDevice::copyTruncated(char* dst, size_t dstSize, const char* src,
                                  const char* what, bool debug) {
  if (dst == NULL || dstSize == 0) return;
  if (src == NULL) { dst[0] = '\0'; return; }

  const size_t maxLen = dstSize - 1;
  const size_t srcLen = strlen(src);
  if (srcLen > maxLen) {
    memcpy(dst, src, maxLen);
    dst[maxLen] = '\0';
    if (debug) {
      Serial.printf("[AltCtrl] WARNING: %s is %u chars, truncated to %u\n",
                    what, (unsigned)srcLen, (unsigned)maxLen);
    }
  } else {
    memcpy(dst, src, srcLen + 1);
  }
}

// ---------------------------------------------------------------------------
// construction / configuration
// ---------------------------------------------------------------------------

AltCtrlDevice::AltCtrlDevice()
    : _udpOpen(false),
      _wifiWasConnected(false),
      _lastWifiRetryMs(0),
      _lastUdpRetryMs(0),
      _lastAnnounceMs(0),
      _controlSeq(1),
      _dataSeq(1),
      _sessionId(0),
      _claimed(false),
      _ownerPort(0),
      _lastPeerHeartbeatMs(0),
      _lastHeartbeatSentMs(0),
      _lastSessionId(0),
      _heartbeatRxCount(0),
      _heartbeatTxCount(0),
      _lastRxWarnMs(0),
      _dedupNext(0),
      _lastInputUs(0),
      _inputRateHz(0),
      _inputPeriodUs(0),
      _inputTxCount(0),
      _boolLatch(0),
      _relPending(false),
      _relType(0),
      _relSeq(0),
      _relLen(0),
      _relRetries(0),
      _relNextMs(0),
      _relToPort(0),
      _inputCount(0),
      _outputCount(0),
      _schemaHash(0),
      _schemaHashDirty(true),
      _outputHandler(NULL),
      _hasOutputSeq(false),
      _lastOutputSeq(0),
      _debug(true) {
  _deviceId[0] = '\0';
  _role[0]     = '\0';
  _name[0]     = '\0';
  _owner[0]    = '\0';
  _ssid[0]     = '\0';
  _pass[0]     = '\0';
  strcpy(_fw, "0.1.0");

  memset(_inputs, 0, sizeof(_inputs));
  memset(_outputs, 0, sizeof(_outputs));
  memset(_inputValues, 0, sizeof(_inputValues));
  memset(_outputValues, 0, sizeof(_outputValues));
  memset(_dedup, 0, sizeof(_dedup));
}

void AltCtrlDevice::setRole(const char* role) {
  copyTruncated(_role, sizeof(_role), role, "role", _debug);
  _schemaHashDirty = true;
}

void AltCtrlDevice::setName(const char* friendlyName) {
  copyTruncated(_name, sizeof(_name), friendlyName, "name", _debug);
}

void AltCtrlDevice::setFirmwareVersion(const char* version) {
  copyTruncated(_fw, sizeof(_fw), version, "fw", _debug);
}

void AltCtrlDevice::setDebug(bool enabled) { _debug = enabled; }

// ---------------------------------------------------------------------------
// schema declaration (stored now, transmitted in M3/M4)
// ---------------------------------------------------------------------------

int AltCtrlDevice::findInput(const char* name) const {
  if (name == NULL) return -1;
  for (int i = 0; i < _inputCount; ++i) {
    if (strcmp(_inputs[i].name, name) == 0) return i;
  }
  return -1;
}

int AltCtrlDevice::findOutput(const char* name) const {
  if (name == NULL) return -1;
  for (int i = 0; i < _outputCount; ++i) {
    if (strcmp(_outputs[i].name, name) == 0) return i;
  }
  return -1;
}

int AltCtrlDevice::addInput(const char* name, AltCtrlType type, uint16_t rateHz,
                            float minValue, float maxValue, const char* unit) {
  if (_inputCount >= ALTCTRL_MAX_INPUTS) {
    if (_debug) Serial.printf("[AltCtrl] addInput(\"%s\") rejected: limit %d reached\n",
                              name ? name : "(null)", ALTCTRL_MAX_INPUTS);
    return -1;
  }
  if (!altctrlIsValidFieldName(name)) {
    if (_debug) Serial.printf("[AltCtrl] addInput rejected: invalid name (max %d chars, [A-Za-z0-9_])\n",
                              ALTCTRL_MAX_NAME_LEN);
    return -1;
  }
  if (altctrlTypeSize(type) == 0) {
    if (_debug) Serial.printf("[AltCtrl] addInput(\"%s\") rejected: unknown type %u\n",
                              name, (unsigned)type);
    return -1;
  }
  if (findInput(name) >= 0) {
    if (_debug) Serial.printf("[AltCtrl] addInput(\"%s\") rejected: duplicate name\n", name);
    return -1;
  }

  AltCtrlFieldDecl& decl = _inputs[_inputCount];
  copyTruncated(decl.name, sizeof(decl.name), name, "input name", _debug);
  decl.type     = type;
  decl.rateHz   = rateHz;
  decl.minValue = minValue;
  decl.maxValue = maxValue;
  copyTruncated(decl.unit, sizeof(decl.unit), unit, "input unit", _debug);

  _inputValues[_inputCount].type = type;
  _inputValues[_inputCount].u    = 0;

  _schemaHashDirty = true;
  const int index = _inputCount++;
  recomputeInputRate();
  return index;
}

// PROTOCOL.md §7.1 (note added with M3): a device has exactly ONE input stream and its packet
// rate is the MAXIMUM of every input's declared `rate`, capped at ALTCTRL_INPUT_MAX_RATE_HZ.
// The per-field `rate` is sampling/freshness metadata for the UI — v1 has no partial updates,
// so different fields cannot possibly use different packet intervals.
void AltCtrlDevice::recomputeInputRate() {
  uint16_t best = 0;
  for (int i = 0; i < _inputCount; ++i) {
    uint16_t r = _inputs[i].rateHz;
    if (r > ALTCTRL_INPUT_MAX_RATE_HZ) r = ALTCTRL_INPUT_MAX_RATE_HZ;
    if (r > best) best = r;
  }
  _inputRateHz   = best;
  _inputPeriodUs = best > 0 ? 1000000u / best : 0u;   // best <= 100, so never 0 when sending
}

int AltCtrlDevice::addOutput(const char* name, AltCtrlType type) {
  if (_outputCount >= ALTCTRL_MAX_OUTPUTS) {
    if (_debug) Serial.printf("[AltCtrl] addOutput(\"%s\") rejected: limit %d reached\n",
                              name ? name : "(null)", ALTCTRL_MAX_OUTPUTS);
    return -1;
  }
  if (!altctrlIsValidFieldName(name)) {
    if (_debug) Serial.printf("[AltCtrl] addOutput rejected: invalid name (max %d chars, [A-Za-z0-9_])\n",
                              ALTCTRL_MAX_NAME_LEN);
    return -1;
  }
  if (altctrlTypeSize(type) == 0) {
    if (_debug) Serial.printf("[AltCtrl] addOutput(\"%s\") rejected: unknown type %u\n",
                              name, (unsigned)type);
    return -1;
  }
  if (findOutput(name) >= 0) {
    if (_debug) Serial.printf("[AltCtrl] addOutput(\"%s\") rejected: duplicate name\n", name);
    return -1;
  }

  AltCtrlFieldDecl& decl = _outputs[_outputCount];
  copyTruncated(decl.name, sizeof(decl.name), name, "output name", _debug);
  decl.type     = type;
  decl.rateHz   = 0;
  decl.minValue = 0.0f;
  decl.maxValue = 0.0f;
  decl.unit[0]  = '\0';

  _outputValues[_outputCount].type = type;
  _outputValues[_outputCount].u    = 0;

  _schemaHashDirty = true;
  return _outputCount++;
}

// FNV-1a over the canonical string defined in PROTOCOL.md §7.3:
//   role + "|" + "name:typeCode" joined by "," + "|" + outputs likewise.
// Fed incrementally so no large scratch buffer is needed.
// rate / min / max / unit deliberately do NOT participate.
uint32_t AltCtrlDevice::schemaHash() {
  if (!_schemaHashDirty) return _schemaHash;

  uint32_t h = ALTCTRL_FNV_OFFSET_BASIS;
  h = altctrlFnv1a(_role, strlen(_role), h);
  h = altctrlFnv1a("|", 1, h);

  char code[8];
  for (int i = 0; i < _inputCount; ++i) {
    if (i > 0) h = altctrlFnv1a(",", 1, h);
    h = altctrlFnv1a(_inputs[i].name, strlen(_inputs[i].name), h);
    h = altctrlFnv1a(":", 1, h);
    const int n = snprintf(code, sizeof(code), "%u", (unsigned)_inputs[i].type);
    if (n > 0 && n < (int)sizeof(code)) h = altctrlFnv1a(code, (size_t)n, h);
  }

  h = altctrlFnv1a("|", 1, h);

  for (int i = 0; i < _outputCount; ++i) {
    if (i > 0) h = altctrlFnv1a(",", 1, h);
    h = altctrlFnv1a(_outputs[i].name, strlen(_outputs[i].name), h);
    h = altctrlFnv1a(":", 1, h);
    const int n = snprintf(code, sizeof(code), "%u", (unsigned)_outputs[i].type);
    if (n > 0 && n < (int)sizeof(code)) h = altctrlFnv1a(code, (size_t)n, h);
  }

  _schemaHash      = h;
  _schemaHashDirty = false;
  return _schemaHash;
}

// ---------------------------------------------------------------------------
// lifecycle
// ---------------------------------------------------------------------------

bool AltCtrlDevice::begin(const char* ssid, const char* password, uint32_t connectTimeoutMs) {
  // Credentials are COPIED, not referenced: update() may reconnect long after a
  // caller-supplied buffer has gone out of scope.
  copyTruncated(_ssid, sizeof(_ssid), ssid, "ssid", _debug);
  copyTruncated(_pass, sizeof(_pass), password, "password", _debug);

  WiFi.mode(WIFI_STA);
  // Modem sleep adds 100-300 ms of jitter (and occasional loss) to UDP. Off.
  WiFi.setSleep(false);

  // Read the factory STA MAC straight from efuse. WiFi.macAddress() can still
  // return all zeros this early on arduino-esp32 3.x (STA netif not yet up),
  // and deviceId() must stay valid even when the connect times out.
  uint8_t mac[6] = {0, 0, 0, 0, 0, 0};
  esp_read_mac(mac, ESP_MAC_WIFI_STA);
  snprintf(_deviceId, sizeof(_deviceId), "%02X:%02X:%02X:%02X:%02X:%02X",
           mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]);

  if (_debug) {
    Serial.println();
    Serial.printf("[AltCtrl] AltCtrlLink - protocol v%d, port %d\n",
                  ALTCTRL_PROTOCOL_VERSION, ALTCTRL_PORT);
    Serial.printf("[AltCtrl] deviceId : %s\n", _deviceId);
    Serial.printf("[AltCtrl] role     : %s\n",
                  _role[0] != '\0' ? _role : "(UNSET - call setRole() before begin())");
    Serial.printf("[AltCtrl] name     : %s\n", _name);
    Serial.printf("[AltCtrl] fw       : %s\n", _fw);
    Serial.printf("[AltCtrl] ssid     : %s\n", _ssid);
    if (_role[0] == '\0') {
      Serial.println("[AltCtrl] WARNING: role is empty - Unity has nothing to match on.");
    }
    Serial.print("[AltCtrl] connecting");
  }

  WiFi.begin(_ssid, _pass);
  const uint32_t startMs = millis();
  while (WiFi.status() != WL_CONNECTED &&
         (uint32_t)(millis() - startMs) < connectTimeoutMs) {
    delay(100);
    if (_debug) Serial.print('.');
  }
  if (_debug) Serial.println();

  _lastWifiRetryMs = millis();

  if (WiFi.status() != WL_CONNECTED) {
    _wifiWasConnected = false;
    if (_debug) {
      Serial.printf("[AltCtrl] WiFi connect timed out after %lu ms; update() retries every %d ms\n",
                    (unsigned long)connectTimeoutMs, ALTCTRL_WIFI_RETRY_MS);
    }
    return false;
  }

  _wifiWasConnected = true;
  onWifiUp();
  return true;
}

void AltCtrlDevice::onWifiUp() {
  const IPAddress ip   = WiFi.localIP();
  const IPAddress mask = WiFi.subnetMask();
  _localIp = ip;

#ifdef ALTCTRL_USE_LIMITED_BROADCAST
  _broadcast = IPAddress(255, 255, 255, 255);
#else
  // Subnet-directed broadcast: localIP | ~subnetMask, byte by byte.
  _broadcast = IPAddress((uint8_t)(ip[0] | (uint8_t)~mask[0]),
                         (uint8_t)(ip[1] | (uint8_t)~mask[1]),
                         (uint8_t)(ip[2] | (uint8_t)~mask[2]),
                         (uint8_t)(ip[3] | (uint8_t)~mask[3]));
#endif

  openUdp();

  // Make the first ANNOUNCE go out on the very next update().
  _lastAnnounceMs = millis() - ALTCTRL_ANNOUNCE_INTERVAL_MS;

  if (_debug) {
    Serial.printf("[AltCtrl] WiFi up  : %u.%u.%u.%u  mask %u.%u.%u.%u  broadcast %u.%u.%u.%u\n",
                  (unsigned)ip[0], (unsigned)ip[1], (unsigned)ip[2], (unsigned)ip[3],
                  (unsigned)mask[0], (unsigned)mask[1], (unsigned)mask[2], (unsigned)mask[3],
                  (unsigned)_broadcast[0], (unsigned)_broadcast[1],
                  (unsigned)_broadcast[2], (unsigned)_broadcast[3]);
    if (!_udpOpen) {
      Serial.printf("[AltCtrl] ERROR: could not bind UDP port %d; retrying every %d ms\n",
                    ALTCTRL_PORT, ALTCTRL_UDP_RETRY_MS);
    } else {
      Serial.printf("[AltCtrl] UDP bound on port %d, announcing every %d ms\n",
                    ALTCTRL_PORT, ALTCTRL_ANNOUNCE_INTERVAL_MS);
    }
  }
}

bool AltCtrlDevice::openUdp() {
  // Always stop before begin: ESP32 core versions differ on whether a repeated
  // begin() on an already-open socket succeeds.
  _udp.stop();
  _udpOpen = (_udp.begin(ALTCTRL_PORT) == 1);
  _lastUdpRetryMs = millis();
  return _udpOpen;
}

void AltCtrlDevice::update() {
  const uint32_t now = millis();
  const bool connected = (WiFi.status() == WL_CONNECTED);

  if (!connected) {
    if (_wifiWasConnected) {
      // Just lost the link.
      _wifiWasConnected = false;
      if (_udpOpen) { _udp.stop(); _udpOpen = false; }
      _lastWifiRetryMs = now;          // wait a full interval before the first retry
      if (_debug) Serial.println("[AltCtrl] WiFi lost");
      // PROTOCOL.md §10.1: losing WiFi from CLAIMED drops the session. The peer cannot be
      // told (the socket is gone); it notices via its own 2500 ms session timeout.
      if (_claimed) endSession("wifi lost");
    }
    // All timing uses unsigned subtraction so millis() wraparound (~49.7 days)
    // is handled automatically.
    if ((uint32_t)(now - _lastWifiRetryMs) >= ALTCTRL_WIFI_RETRY_MS) {
      _lastWifiRetryMs = now;
      if (_ssid[0] != '\0') {
        if (_debug) Serial.println("[AltCtrl] WiFi reconnecting...");
        // disconnect() + begin() rather than reconnect(): reconnect() can fail
        // outright if the module never completed a connection.
        WiFi.disconnect();
        WiFi.begin(_ssid, _pass);
      }
    }
    return;
  }

  // A DHCP renewal (or the router handing out a new lease) can change the address WITHOUT the
  // link ever reporting disconnected. An all-zero address is a transient state mid-renewal, not
  // a new address: wait for the real one.
  const IPAddress currentIp = WiFi.localIP();
  const bool ipChanged = !(currentIp == _localIp) && !(currentIp == IPAddress((uint32_t)0));

  if (!_wifiWasConnected) {
    _wifiWasConnected = true;
    onWifiUp();
  } else if (ipChanged) {
    if (_debug) {
      Serial.printf("[AltCtrl] IP changed %u.%u.%u.%u -> %u.%u.%u.%u, rebinding\n",
                    (unsigned)_localIp[0], (unsigned)_localIp[1],
                    (unsigned)_localIp[2], (unsigned)_localIp[3],
                    (unsigned)currentIp[0], (unsigned)currentIp[1],
                    (unsigned)currentIp[2], (unsigned)currentIp[3]);
    }
    // Unity keys a session by this device's source address, so everything sent from the new one
    // would be ignored and the session would die on its 2.5 s timeout regardless. End it now,
    // exactly like "wifi lost" (§10.1). onWifiUp() then rebuilds the broadcast address and the
    // socket, and the next ANNOUNCE tells every Unity instance where the device lives now.
    if (_claimed) endSession("ip changed");
    onWifiUp();
  } else if (!_udpOpen && (uint32_t)(now - _lastUdpRetryMs) >= ALTCTRL_UDP_RETRY_MS) {
    // onWifiUp() only runs on the disconnected -> connected edge, so without this a single
    // failed bind (lwIP still holding the old PCB, socket table momentarily full) would leave
    // the device on WiFi but mute — no ANNOUNCE, no RX — until WiFi happened to drop.
    // Every send path already bails on !_udpOpen, so nothing else needs to change.
    if (openUdp()) {
      _lastAnnounceMs = now - ALTCTRL_ANNOUNCE_INTERVAL_MS;
      if (_debug) Serial.printf("[AltCtrl] UDP bound on port %d (retry)\n", ALTCTRL_PORT);
    }
  }

  pumpReceive();

  // pumpReceive() may have just written _lastPeerHeartbeatMs / _lastHeartbeatSentMs with a
  // timestamp LATER than the `now` captured at the top of update() (beginSession() and
  // handleHeartbeat() both call millis() themselves). Re-read the clock here.
  //
  // RULE: any timestamp that pumpReceive() can refresh must NEVER be subtracted from a `now`
  // sampled before pumpReceive(). Unsigned wraparound turns that negative delta into ~4.29e9,
  // which is >= every timeout in this file — a fresh session would be torn down by
  // "peer heartbeat timeout" in the very same update() that created it.
  const uint32_t now2 = millis();

  if (_claimed) {
    if ((uint32_t)(now2 - _lastPeerHeartbeatMs) >= ALTCTRL_SESSION_TIMEOUT_MS) {
      // No HEARTBEAT (or any other session traffic) from the owner for 2.5 s: the owner
      // process was killed, crashed, or the link died. PROTOCOL.md §6.7.
      endSession("peer heartbeat timeout");
    } else if ((uint32_t)(now2 - _lastHeartbeatSentMs) >= ALTCTRL_HEARTBEAT_INTERVAL_MS) {
      _lastHeartbeatSentMs = now2;
      sendHeartbeat();
    }
  }

  // The session may have just ended above, so re-test _claimed rather than reusing the block.
  if (_claimed) {
    tickReliable(now2);

    // Catch-up scheduling: advancing by exactly one period keeps the LONG-TERM average right
    // even though loop() adds a few ms of jitter (a sketch typically ends in delay(5)). Simply
    // writing `_lastInputUs = nowUs` would make every packet land a little late and the measured
    // rate would sit systematically below the declared one. Sampled after pumpReceive() for the
    // same reason as now2: beginSession() stamps _lastInputUs with its own micros().
    const uint32_t nowUs = micros();
    if (_inputPeriodUs != 0u && (uint32_t)(nowUs - _lastInputUs) >= _inputPeriodUs) {
      sendInput();
      _lastInputUs += _inputPeriodUs;
      // ...but never try to make up a long stall (WiFi hiccup, a long delay() in the sketch):
      // re-align instead of firing a burst of back-to-back packets.
      if ((uint32_t)(nowUs - _lastInputUs) > _inputPeriodUs * 4u) {
        _lastInputUs = nowUs;
      }
    }
  }

  // ANNOUNCE keeps running at 1 Hz in BOTH states (PROTOCOL.md §4.4) — that is the only way
  // other Unity instances can see that this device exists and who owns it. `_lastAnnounceMs`
  // is not touched by pumpReceive(), but use now2 anyway so no one has to re-derive which of
  // the two clock samples is safe here.
  if ((uint32_t)(now2 - _lastAnnounceMs) >= ALTCTRL_ANNOUNCE_INTERVAL_MS) {
    _lastAnnounceMs = now2;
    sendAnnounce();
  }
}

// ---------------------------------------------------------------------------
// ANNOUNCE (PROTOCOL.md §6.1)
// ---------------------------------------------------------------------------

void AltCtrlDevice::sendAnnounce() {
  if (!_udpOpen) return;

  uint8_t* payload = _txBuf + ALTCTRL_HEADER_SIZE;
  const int cap = (int)(ALTCTRL_MAX_PACKET - ALTCTRL_HEADER_SIZE);   // 1188

  // status / owner / sessionId are read straight off the live session state, so this one
  // snprintf covers both the IDLE and the CLAIMED broadcast (PROTOCOL.md §4.4). _owner has
  // already been ASCII-sanitised by beginSession(), which is what keeps this JSON legal even
  // if a client on the LAN sends a `claimer` containing a quote or a backslash.
  const int n = snprintf((char*)payload, (size_t)cap,
                         "{\"deviceId\":\"%s\",\"role\":\"%s\",\"status\":\"%s\","
                         "\"protocol\":%d,\"fw\":\"%s\",\"name\":\"%s\","
                         "\"uptimeMs\":%lu,\"owner\":\"%s\",\"sessionId\":%u}",
                         _deviceId, _role, _claimed ? "claimed" : "idle",
                         ALTCTRL_PROTOCOL_VERSION, _fw, _name,
                         (unsigned long)millis(), _owner, (unsigned)_sessionId);

  if (n < 0) {
    if (_debug) Serial.println("[AltCtrl] ANNOUNCE encoding error, skipped");
    return;
  }
  // snprintf returns the length it WOULD have written. If that is >= cap the
  // JSON in the buffer is truncated and therefore unparseable - sending it would
  // only produce a decode error on the other end, so drop this broadcast.
  if (n >= cap) {
    if (_debug) Serial.println("[AltCtrl] ANNOUNCE payload truncated, skipped");
    return;
  }
  // Past the check above, n is guaranteed to equal the number of bytes actually
  // written (excluding the NUL, which is not transmitted).

  altctrlWriteHeader(_txBuf, ALTCTRL_MSG_ANNOUNCE, _controlSeq++, /*sessionId*/ 0,
                     ALTCTRL_FLAG_JSON);

  _udp.beginPacket(_broadcast, ALTCTRL_PORT);
  _udp.write(_txBuf, (size_t)(ALTCTRL_HEADER_SIZE + n));
  _udp.endPacket();

  if (_debug) {
    Serial.printf("[AltCtrl] ANNOUNCE -> %u.%u.%u.%u:%d (len=%d)\n",
                  (unsigned)_broadcast[0], (unsigned)_broadcast[1],
                  (unsigned)_broadcast[2], (unsigned)_broadcast[3],
                  ALTCTRL_PORT, ALTCTRL_HEADER_SIZE + n);
  }
}

// Drain whatever arrived so the lwIP receive buffers do not fill up, then dispatch by msgType.
//
// Validation order follows PROTOCOL.md §3.2, with the dedup check hoisted ahead of step 6 —
// see the note added to §3.2 with M2 and D11 of the M2 plan. In short: a RELEASE retransmit
// arrives AFTER the session it belongs to has ended, so checking sessionId first would drop it
// and the sender could never collect its ACK.
void AltCtrlDevice::pumpReceive() {
  if (!_udpOpen) return;

  int packetSize;
  int packetGuard = 0;
  while ((packetSize = _udp.parsePacket()) > 0 && packetGuard++ < 16) {
    // Capture the source endpoint IMMEDIATELY, BEFORE anything below can send: the
    // beginPacket()/endPacket() inside sendAck() & friends clobbers WiFiUDP's remote fields,
    // and a reply that goes to the previous sender (or 0.0.0.0) is a nightmare to diagnose.
    const IPAddress from     = _udp.remoteIP();
    const uint16_t  fromPort = _udp.remotePort();

    int toRead = packetSize;
    if (toRead > (int)sizeof(_rxBuf)) toRead = (int)sizeof(_rxBuf);

    const int got = _udp.read(_rxBuf, (size_t)toRead);

    // The datagram MUST be consumed completely: WiFiUDP::parsePacket() will not
    // hand over the next packet while the current receive buffer still holds data.
    uint8_t scratch[64];
    int drainGuard = 0;
    while (_udp.available() > 0 && drainGuard++ < 64) {
      if (_udp.read(scratch, sizeof(scratch)) <= 0) break;
    }

    // PROTOCOL.md §3.2 step 5. This MUST be judged on packetSize, not on `got`: the read above
    // is clamped to sizeof(_rxBuf) == ALTCTRL_MAX_PACKET, so `got > ALTCTRL_MAX_PACKET` is dead
    // code and an oversized datagram would sail through as a truncated-but-"valid" packet —
    // i.e. half a JSON object handed to handleClaim(). The drain above already ran, so it is
    // safe to bail out here.
    if (packetSize > ALTCTRL_MAX_PACKET) {
      if (_debug && logThrottled(millis())) {
        Serial.printf("[AltCtrl] rx dropped: %d bytes exceeds the %d byte cap\n",
                      packetSize, ALTCTRL_MAX_PACKET);
      }
      continue;
    }

    if (got < ALTCTRL_HEADER_SIZE) continue;

    uint8_t  type    = 0;
    uint32_t seq     = 0;
    uint16_t session = 0;
    uint8_t  flags   = 0;
    if (!altctrlParseHeader(_rxBuf, (size_t)got, &type, &seq, &session, &flags)) {
      continue;                       // foreign / wrong-version traffic on 47600
    }

    const uint8_t* payload    = _rxBuf + ALTCTRL_HEADER_SIZE;
    const int      payloadLen = got - ALTCTRL_HEADER_SIZE;

    // §4.1 / §4.3: a retransmission reuses the same seq. Re-send the cached ACK once and do
    // NOT re-apply the side effects. Only RELIABLE control messages are tracked (see the
    // _dedup comment in AltCtrlDevice.h).
    if (flags & ALTCTRL_FLAG_RELIABLE) {
      const uint32_t nowMs = millis();
      const int hit = dedupFind((uint32_t)from, fromPort, type, seq, nowMs);
      if (hit >= 0) {
        const AltCtrlDedupEntry& e = _dedup[hit];
        // The ACK's `msg` text is not cached (not worth the RAM); a duplicate always
        // re-ACKs with an empty msg. Everything the sender actually keys off — ackType,
        // ackSeq, ok, the JSON sessionId and the header sessionId — is reproduced exactly.
        sendAck(from, fromPort, e.msgType, e.seq, e.ok, e.ackJsonSession, e.ackHeaderSession, "");
        if (_debug) {
          Serial.printf("[AltCtrl] duplicate 0x%02X seq=%lu from %u.%u.%u.%u:%u, "
                        "re-ACK only (session unchanged)\n",
                        (unsigned)type, (unsigned long)seq,
                        (unsigned)from[0], (unsigned)from[1], (unsigned)from[2], (unsigned)from[3],
                        (unsigned)fromPort);
        }
        continue;
      }
    }

    switch (type) {
      case ALTCTRL_MSG_CLAIM:
        // No sessionId check: a CLAIM's header sessionId is always 0 (§4.2).
        handleClaim(payload, payloadLen, seq, from, fromPort);
        break;

      case ALTCTRL_MSG_RELEASE:
        if (sessionMatches(session, from, fromPort)) {
          handleRelease(payload, payloadLen, seq, from, fromPort);
        }
        break;

      case ALTCTRL_MSG_HEARTBEAT:
        if (sessionMatches(session, from, fromPort)) {
          handleHeartbeat(payload, payloadLen, from, fromPort);
        }
        break;

      case ALTCTRL_MSG_ACK:
        // An ACK acknowledges an in-session message, so §4.2 requires the header session id to
        // be validated before it is acted on.
        if (sessionMatches(session, from, fromPort)) {
          handleAck(payload, payloadLen);
        }
        break;

      case ALTCTRL_MSG_OUTPUT:
        // §4.2: an in-session message, so the header session id is validated before it is
        // acted on — that is what stops the previous owner's in-flight packets from driving
        // this device's outputs after somebody else claimed it.
        if (sessionMatches(session, from, fromPort)) {
          handleOutput(payload, payloadLen, seq);
        }
        break;

      case ALTCTRL_MSG_ANNOUNCE:
        // Our own broadcast loops back on some stacks. Ignore silently.
        break;

      default:
        // §1: receivers MUST ignore unknown msgTypes.
        break;
    }
  }
}

// ---------------------------------------------------------------------------
// M2 — sessions (PROTOCOL.md §4.4, §6.2-§6.7)
// ---------------------------------------------------------------------------

// True at most once per second, so a misbehaving peer cannot flood the serial monitor.
bool AltCtrlDevice::logThrottled(uint32_t nowMs) {
  if (_lastRxWarnMs != 0 && (uint32_t)(nowMs - _lastRxWarnMs) < 1000) return false;
  _lastRxWarnMs = nowMs;
  return true;
}

// Keeps printable ASCII except the two characters that would break the ANNOUNCE JSON this
// string is pasted into verbatim. Truncates to dstSize-1 and always NUL-terminates, so it
// also replaces copyTruncated() for this field.
void AltCtrlDevice::altctrlSanitizeLabel(char* dst, size_t dstSize, const char* src) {
  if (dst == NULL || dstSize == 0) return;
  if (src == NULL) { dst[0] = '\0'; return; }

  const size_t cap = dstSize - 1;
  size_t o = 0;
  for (size_t i = 0; src[i] != '\0' && o < cap; ++i) {
    const unsigned char c = (unsigned char)src[i];
    const bool printable = (c >= 0x20 && c <= 0x7E);
    dst[o++] = (printable && c != '"' && c != '\\') ? (char)c : '_';
  }
  dst[o] = '\0';
}

// A session message is accepted only when the session id AND the source endpoint match.
// NOTE: §4.2 only requires the sessionId check; matching the owner endpoint on top of it is an
// IMPLEMENTATION-LEVEL TIGHTENING (v1 has no authentication, §11), exactly like the 3 s TTL on
// the dedup table. It can only ever reject more, never less, and does not change the wire format.
bool AltCtrlDevice::sessionMatches(uint16_t hdrSession, const IPAddress& from, uint16_t port) const {
  return _claimed && hdrSession != 0 && hdrSession == _sessionId &&
         from == _ownerIp && port == _ownerPort;
}

void AltCtrlDevice::handleClaim(const uint8_t* payload, int payloadLen, uint32_t seq,
                                const IPAddress& from, uint16_t fromPort) {
  // Both buffers start as empty strings. Never hand an uninitialised stack buffer to strcmp():
  // that is UB, and a CLAIM without a `role` key is trivially producible from the LAN.
  char role   [ALTCTRL_MAX_ROLE_LEN  + 1] = {0};
  char claimer[ALTCTRL_MAX_LABEL_LEN + 1] = {0};

  const char* json    = (const char*)payload;
  const size_t jsonLen = payloadLen > 0 ? (size_t)payloadLen : 0;

  const bool haveRole = altctrlJsonGetString(json, jsonLen, "role", role, sizeof(role));
  if (!altctrlJsonGetString(json, jsonLen, "claimer", claimer, sizeof(claimer))) {
    strcpy(claimer, "unknown");
  }

  const uint32_t nowMs = millis();

  // A missing `role` is treated exactly like a mismatch (§6.2 rejects on role, and a claim
  // that does not state one cannot be honoured).
  if (!haveRole || strcmp(_role, role) != 0) {
    char msg[64];
    // The message echoes THIS DEVICE's own role — a compile-time-known safe string. Never
    // echo the role the peer sent: it would flow straight back out through JSON.
    if (haveRole) {
      snprintf(msg, sizeof(msg), "role mismatch: device is %s", _role);
    } else {
      strcpy(msg, "missing role");
    }
    sendAck(from, fromPort, ALTCTRL_MSG_CLAIM, seq, /*ok*/ false,
            /*jsonSession*/ 0, /*headerSession*/ 0, msg);
    dedupRecord((uint32_t)from, fromPort, ALTCTRL_MSG_CLAIM, seq, nowMs, false, 0, 0);
    if (_debug) {
      Serial.printf("[AltCtrl] CLAIM from %u.%u.%u.%u:%u rejected (%s)\n",
                    (unsigned)from[0], (unsigned)from[1], (unsigned)from[2], (unsigned)from[3],
                    (unsigned)fromPort, msg);
    }
    return;
  }

  if (_claimed) {
    if (from == _ownerIp && fromPort == _ownerPort) {
      // Same endpoint, new seq: an idempotent re-claim, not a retransmit (a retransmit would
      // have been caught by the dedup table). Keep the existing session id and just refresh.
      // The owner LABEL must be refreshed too: a brand new process can land on the same
      // ephemeral port (notably right after restarting Unity), and leaving the previous
      // process's label in ANNOUNCE would make "who owns this device" plainly wrong.
      altctrlSanitizeLabel(_owner, sizeof(_owner), claimer);
      _lastPeerHeartbeatMs = nowMs;
      sendAck(from, fromPort, ALTCTRL_MSG_CLAIM, seq, /*ok*/ true,
              /*jsonSession*/ _sessionId, /*headerSession*/ 0, "");
      dedupRecord((uint32_t)from, fromPort, ALTCTRL_MSG_CLAIM, seq, nowMs, true, _sessionId, 0);
      if (_debug) {
        Serial.printf("[AltCtrl] CLAIM from %u.%u.%u.%u:%u claimer=\"%s\" -> session %u (idempotent)\n",
                      (unsigned)from[0], (unsigned)from[1], (unsigned)from[2], (unsigned)from[3],
                      (unsigned)fromPort, _owner, (unsigned)_sessionId);
      }
      // §6.6 (note added with M3): SCHEMA goes out after EVERY successful CLAIM ACK, including
      // this idempotent branch. No new session is created here, but the peer is very likely a
      // brand new process that has never seen our schema.
      sendSchema();
      return;
    }

    // Somebody else. §6.2 -> BUSY.
    //
    // BUSY is deliberately NOT recorded in the dedup table: it is unreliable, it is not an ACK,
    // and the rejected CLAIM will keep retransmitting. Each retransmit must produce another
    // BUSY (any one of them getting through ends the claimer's attempt). Recording it here
    // would instead send the retransmit down the "re-ACK" path and fabricate an ACK that was
    // never issued — the claimer would believe it owns the device.
    sendBusy(from, fromPort, seq);
    if (_debug) {
      Serial.printf("[AltCtrl] BUSY -> %u.%u.%u.%u:%u (owned by \"%s\", session %u)\n",
                    (unsigned)from[0], (unsigned)from[1], (unsigned)from[2], (unsigned)from[3],
                    (unsigned)fromPort, _owner, (unsigned)_sessionId);
    }
    return;
  }

  beginSession(from, fromPort, claimer);
  sendAck(from, fromPort, ALTCTRL_MSG_CLAIM, seq, /*ok*/ true,
          /*jsonSession*/ _sessionId, /*headerSession*/ 0, "");
  dedupRecord((uint32_t)from, fromPort, ALTCTRL_MSG_CLAIM, seq, nowMs, true, _sessionId, 0);

  if (_debug) {
    Serial.printf("[AltCtrl] CLAIM from %u.%u.%u.%u:%u claimer=\"%s\" role ok -> session %u\n",
                  (unsigned)from[0], (unsigned)from[1], (unsigned)from[2], (unsigned)from[3],
                  (unsigned)fromPort, _owner, (unsigned)_sessionId);
  }

  // ACK first, SCHEMA second, and the order matters: SCHEMA is a session message (§4.2), so
  // Unity can only accept it once the CLAIM-ACK has told it the session id.
  sendSchema();
}

void AltCtrlDevice::handleRelease(const uint8_t* payload, int payloadLen, uint32_t seq,
                                  const IPAddress& from, uint16_t fromPort) {
  char reason[24] = {0};
  if (!altctrlJsonGetString((const char*)payload, payloadLen > 0 ? (size_t)payloadLen : 0,
                            "reason", reason, sizeof(reason))) {
    strcpy(reason, "?");
  }

  const uint16_t dyingSession = _sessionId;

  // ACK FIRST, then tear the session down: an in-session ACK must carry the session id that is
  // still live at the moment of sending (§4.2 / §6.3).
  sendAck(from, fromPort, ALTCTRL_MSG_RELEASE, seq, /*ok*/ true,
          /*jsonSession*/ 0, /*headerSession*/ dyingSession, "");
  // The cached header session id is the one that is about to become invalid — that is correct:
  // a retransmitted RELEASE must get back a byte-identical ACK (D11).
  dedupRecord((uint32_t)from, fromPort, ALTCTRL_MSG_RELEASE, seq, millis(), true, 0, dyingSession);

  if (_debug) {
    Serial.printf("[AltCtrl] RELEASE from %u.%u.%u.%u:%u reason=\"%s\"\n",
                  (unsigned)from[0], (unsigned)from[1], (unsigned)from[2], (unsigned)from[3],
                  (unsigned)fromPort, reason);
  }

  endSession("release");
}

void AltCtrlDevice::handleHeartbeat(const uint8_t* payload, int payloadLen,
                                    const IPAddress& from, uint16_t fromPort) {
  (void)payload;      // `t` and `seqAck` are diagnostics only (§6.7); nothing here acts on them
  (void)payloadLen;
  (void)from;
  (void)fromPort;

  _lastPeerHeartbeatMs = millis();     // this is the ONLY thing a heartbeat does
  _heartbeatRxCount++;

  // 2 Hz would drown the serial monitor, so summarise every 10th (~5 s). The tx counter in the
  // same line is the evidence that the heartbeat really is bidirectional.
  if (_debug && (_heartbeatRxCount % 10) == 0) {
    Serial.printf("[AltCtrl] heartbeat session %u  rx=%lu tx=%lu\n",
                  (unsigned)_sessionId,
                  (unsigned long)_heartbeatRxCount, (unsigned long)_heartbeatTxCount);
  }
  // No ACK: HEARTBEAT is unreliable (§6.7).
}

// _claimed == true changes exactly four things, and nothing else:
//   1. sendAnnounce() reports status/owner/sessionId from the live state (no code change there);
//   2. update() starts sending HEARTBEAT and enforces the 2500 ms peer timeout;
//   3. a CLAIM from any other endpoint is answered with BUSY;
//   4. ANNOUNCE keeps broadcasting at 1 Hz, UNCHANGED — never wrap it in `if (!_claimed)`,
//      it is the only way other Unity instances can see who owns this device (§4.4).
void AltCtrlDevice::beginSession(const IPAddress& from, uint16_t port, const char* claimer) {
  // Random, non-zero (§4.2), and never the id we just retired: that guarantees any packet still
  // in flight from the previous session is rejected by the sessionId mismatch rule.
  uint16_t s;
  do {
    s = (uint16_t)(esp_random() & 0xFFFFu);
  } while (s == 0 || s == _lastSessionId);

  _sessionId     = s;
  _lastSessionId = s;
  _ownerIp       = from;
  _ownerPort     = port;
  altctrlSanitizeLabel(_owner, sizeof(_owner), claimer);   // D13: sanitise BEFORE it is stored
  _claimed       = true;

  // Both stamps are taken NOW, which is necessarily later than the `now` sampled at the top of
  // update(). That is exactly why update() re-reads the clock into now2 after pumpReceive().
  _lastPeerHeartbeatMs = millis();
  _lastHeartbeatSentMs = millis() - ALTCTRL_HEARTBEAT_INTERVAL_MS;   // first beat goes out at once
  _heartbeatRxCount = 0;
  _heartbeatTxCount = 0;

  // Recompute here as well: a sketch is free to call addInput() after begin().
  recomputeInputRate();
  _lastInputUs  = micros() - _inputPeriodUs;      // first INPUT goes out on the very next tick
  _inputTxCount = 0;
  // A tap from before the claim is not an event of THIS session.
  _boolLatch    = 0;

  // The OUTPUT seq filter starts over for every session (see the note in the header), and
  // clearing _hasOutputSeq is also what makes the session's first OUTPUT fire onOutput() for
  // every field rather than only the changed ones.
  _hasOutputSeq  = false;
  _lastOutputSeq = 0;
}

void AltCtrlDevice::endSession(const char* reason) {
  _claimed   = false;
  _sessionId = 0;
  _owner[0]  = '\0';
  _ownerIp   = IPAddress();
  _ownerPort = 0;
  // Never keep retransmitting into a session that no longer exists.
  _relPending = false;
  // The dedup table is deliberately NOT cleared: it is keyed by source endpoint, not by
  // session, and a RELEASE retransmit arrives after exactly this point (D11).
  if (_debug) {
    Serial.printf("[AltCtrl] session ended (%s) -> idle\n", reason != NULL ? reason : "?");
  }
}

// ---------------------------------------------------------------------------
// M2 — outbound control messages
// ---------------------------------------------------------------------------

// Every field of the ACK is always written. Unity decodes with JsonUtility, where a MISSING
// field silently becomes the type default — omitting `ok` would read as "rejected" (§6.3).
void AltCtrlDevice::sendAck(const IPAddress& to, uint16_t port, uint8_t ackType, uint32_t ackSeq,
                            bool ok, uint16_t jsonSessionId, uint16_t headerSessionId,
                            const char* msg) {
  if (!_udpOpen) return;

  char safeMsg[64];
  altctrlSanitizeLabel(safeMsg, sizeof(safeMsg), msg);     // msg is embedded verbatim in JSON

  uint8_t* payload = _txBuf + ALTCTRL_HEADER_SIZE;
  const int cap = (int)(ALTCTRL_MAX_PACKET - ALTCTRL_HEADER_SIZE);
  const int n = snprintf((char*)payload, (size_t)cap,
                         "{\"ackType\":%u,\"ackSeq\":%lu,\"ok\":%s,"
                         "\"sessionId\":%u,\"msg\":\"%s\"}",
                         (unsigned)ackType, (unsigned long)ackSeq, ok ? "true" : "false",
                         (unsigned)jsonSessionId, safeMsg);
  if (n < 0 || n >= cap) {
    if (_debug) Serial.println("[AltCtrl] ACK encoding error, skipped");
    return;
  }

  altctrlWriteHeader(_txBuf, ALTCTRL_MSG_ACK, _controlSeq++, headerSessionId, ALTCTRL_FLAG_JSON);
  _udp.beginPacket(to, port);          // always the SOURCE endpoint of the request (§2.2)
  _udp.write(_txBuf, (size_t)(ALTCTRL_HEADER_SIZE + n));
  _udp.endPacket();
}

// PROTOCOL.md §6.4: the header sessionId is ALWAYS 0. If it carried the current owner's id the
// claimer — whose own session is still 0 — would drop BUSY by the mismatch rule and its CLAIM
// could only ever time out.
void AltCtrlDevice::sendBusy(const IPAddress& to, uint16_t port, uint32_t ackSeq) {
  if (!_udpOpen) return;

  uint8_t* payload = _txBuf + ALTCTRL_HEADER_SIZE;
  const int cap = (int)(ALTCTRL_MAX_PACKET - ALTCTRL_HEADER_SIZE);
  const int n = snprintf((char*)payload, (size_t)cap,
                         "{\"ackSeq\":%lu,\"owner\":\"%s\",\"reason\":\"claimed\"}",
                         (unsigned long)ackSeq, _owner);
  if (n < 0 || n >= cap) {
    if (_debug) Serial.println("[AltCtrl] BUSY encoding error, skipped");
    return;
  }

  altctrlWriteHeader(_txBuf, ALTCTRL_MSG_BUSY, _controlSeq++, /*sessionId*/ 0, ALTCTRL_FLAG_JSON);
  _udp.beginPacket(to, port);
  _udp.write(_txBuf, (size_t)(ALTCTRL_HEADER_SIZE + n));
  _udp.endPacket();
}

// PROTOCOL.md §6.7: session message, so the header carries the live session id.
// `t` is this device's own millisecond clock (diagnostics only) and `seqAck` stays 0 until
// there is a data domain to acknowledge (M3).
void AltCtrlDevice::sendHeartbeat() {
  if (!_udpOpen || !_claimed) return;

  uint8_t* payload = _txBuf + ALTCTRL_HEADER_SIZE;
  const int cap = (int)(ALTCTRL_MAX_PACKET - ALTCTRL_HEADER_SIZE);
  const int n = snprintf((char*)payload, (size_t)cap,
                         "{\"t\":%lu,\"seqAck\":0}", (unsigned long)millis());
  if (n < 0 || n >= cap) return;

  altctrlWriteHeader(_txBuf, ALTCTRL_MSG_HEARTBEAT, _controlSeq++, _sessionId, ALTCTRL_FLAG_JSON);
  _udp.beginPacket(_ownerIp, _ownerPort);
  _udp.write(_txBuf, (size_t)(ALTCTRL_HEADER_SIZE + n));
  _udp.endPacket();

  _heartbeatTxCount++;
}

// ---------------------------------------------------------------------------
// M2 — control-domain dedup ring (PROTOCOL.md §4.1)
// ---------------------------------------------------------------------------

// Returns the slot index of a live matching entry, or -1.
// The 3 s TTL is an implementation-level tightening of "the last 8 triples": a sender gives up
// retransmitting after ~1.2 s (§4.3), so no genuine retransmit can be missed, while a stale
// entry can no longer produce a phantom hit after a peer restarts and reuses both its ephemeral
// port and a low seq. Stricter only; the wire format is untouched.
int AltCtrlDevice::dedupFind(uint32_t ip, uint16_t port, uint8_t msgType, uint32_t seq,
                             uint32_t nowMs) const {
  for (int i = 0; i < ALTCTRL_DEDUP_SLOTS; ++i) {
    const AltCtrlDedupEntry& e = _dedup[i];
    if (!e.used) continue;
    if ((uint32_t)(nowMs - e.atMs) >= ALTCTRL_DEDUP_TTL_MS) continue;
    if (e.ip == ip && e.port == port && e.msgType == msgType && e.seq == seq) return i;
  }
  return -1;
}

void AltCtrlDevice::dedupRecord(uint32_t ip, uint16_t port, uint8_t msgType, uint32_t seq,
                                uint32_t nowMs, bool ok, uint16_t ackJsonSession,
                                uint16_t ackHeaderSession) {
  AltCtrlDedupEntry& e = _dedup[_dedupNext];
  e.ip               = ip;
  e.seq              = seq;
  e.atMs             = nowMs;
  e.port             = port;
  e.ackJsonSession   = ackJsonSession;
  e.ackHeaderSession = ackHeaderSession;
  e.msgType          = msgType;
  e.ok               = ok;
  e.used             = true;
  _dedupNext = (uint8_t)((_dedupNext + 1) % ALTCTRL_DEDUP_SLOTS);
}

// ---------------------------------------------------------------------------
// M3 — device-side reliable send (PROTOCOL.md §4.3)
// ---------------------------------------------------------------------------

// Appends one printf-formatted chunk at dst + *off. Returns false — leaving *off untouched —
// when the chunk would not fit. snprintf returns the length it WOULD have written, so this
// check is the only thing standing between us and half a JSON object on the wire, which makes
// JsonUtility throw and presents as "the device is clearly sending SCHEMA, Unity sees nothing".
static bool altctrlAppend(char* dst, int cap, int* off, const char* fmt, ...) {
  if (dst == NULL || off == NULL || *off < 0 || *off >= cap) return false;
  va_list args;
  va_start(args, fmt);
  const int n = vsnprintf(dst + *off, (size_t)(cap - *off), fmt, args);
  va_end(args);
  if (n < 0 || n >= cap - *off) return false;
  *off += n;
  return true;
}

// min/max are DISPLAY ranges only, but they are printed with %.6f into JSON. "%g" would emit
// things like 1e-07, and inf/nan are not legal JSON at all — either one risks failing the parse
// of the WHOLE schema. Clamp instead; nobody's display range needs more than +/-1e9.
static float altctrlSafeDisplayValue(float v) {
  if (!(v == v))  return 0.0f;          // NaN
  if (v >  1e9f)  return  1e9f;         // also catches +inf
  if (v < -1e9f)  return -1e9f;         // also catches -inf
  return v;
}

// The payload must ALREADY sit in _relBuf + ALTCTRL_HEADER_SIZE. This only writes the header,
// records the retransmit slot and sends the first copy (without the RETRANSMIT bit).
void AltCtrlDevice::sendReliable(uint8_t msgType, uint16_t sessionId, int payloadLen,
                                 const IPAddress& to, uint16_t port) {
  if (!_udpOpen || payloadLen < 0) return;
  if (ALTCTRL_HEADER_SIZE + payloadLen > ALTCTRL_MAX_PACKET) return;

  if (_relPending && _debug) {
    // v1 has exactly one RELIABLE device message (SCHEMA) and at most one per session, so this
    // cannot normally happen. Overwriting is a safe fallback, not a design.
    Serial.println("[AltCtrl] WARNING: a reliable send was still pending; it is being replaced");
  }

  const uint32_t seq = _controlSeq++;
  altctrlWriteHeader(_relBuf, msgType, seq, sessionId,
                     ALTCTRL_FLAG_JSON | ALTCTRL_FLAG_RELIABLE);

  _relType    = msgType;
  _relSeq     = seq;
  _relLen     = (uint16_t)(ALTCTRL_HEADER_SIZE + payloadLen);
  _relToIp    = to;
  _relToPort  = port;
  _relRetries = 0;
  _relNextMs  = millis() + ALTCTRL_CONTROL_RETRY_MS;
  _relPending = true;

  _udp.beginPacket(to, port);
  _udp.write(_relBuf, (size_t)_relLen);
  _udp.endPacket();
}

// PROTOCOL.md §4.3: retransmit every 200 ms, REUSING the same seq, up to 5 times, then give up.
void AltCtrlDevice::tickReliable(uint32_t nowMs) {
  if (!_relPending) return;
  if ((int32_t)(nowMs - _relNextMs) < 0) return;      // signed compare handles millis() wrap

  if (_relRetries >= ALTCTRL_CONTROL_MAX_RETRIES) {
    _relPending = false;
    if (_debug) {
      Serial.printf("[AltCtrl] SCHEMA not acknowledged after %d retries "
                    "(session continues; Unity will show \"no schema\")\n",
                    ALTCTRL_CONTROL_MAX_RETRIES);
    }
    return;
  }

  // In place, so the retransmit is byte-identical apart from this one bit (§4.3).
  _relBuf[10] |= ALTCTRL_FLAG_RETRANSMIT;
  if (_udpOpen) {
    _udp.beginPacket(_relToIp, _relToPort);
    _udp.write(_relBuf, (size_t)_relLen);
    _udp.endPacket();
  }
  _relRetries++;
  _relNextMs += ALTCTRL_CONTROL_RETRY_MS;

  // Same rule as the INPUT pacing above: if update() was blocked for a while, do NOT fire the
  // arrears back to back. The 5-retry cap keeps that harmless, but it would compress a 1 s
  // retransmit window into a few milliseconds and defeat the point of retransmitting.
  if ((int32_t)(nowMs - _relNextMs) > (int32_t)(ALTCTRL_CONTROL_RETRY_MS * 2)) {
    _relNextMs = nowMs + ALTCTRL_CONTROL_RETRY_MS;
  }
}

// `ok` is deliberately NOT parsed. AltCtrlJson.h only extracts strings and integers (true/false
// is out of reach), and there is nothing useful the device could do about ok:false anyway —
// Unity reports the reason in its UI and releases the device. This omission is intentional.
void AltCtrlDevice::handleAck(const uint8_t* payload, int payloadLen) {
  if (!_relPending) return;

  const char*  json    = (const char*)payload;
  const size_t jsonLen = payloadLen > 0 ? (size_t)payloadLen : 0;

  long ackType = 0;
  long ackSeq  = 0;
  if (!altctrlJsonGetInt(json, jsonLen, "ackType", &ackType)) return;
  if (!altctrlJsonGetInt(json, jsonLen, "ackSeq", &ackSeq)) return;

  if ((uint8_t)ackType != _relType || (uint32_t)ackSeq != _relSeq) return;

  _relPending = false;
  if (_debug) {
    Serial.printf("[AltCtrl] SCHEMA acked (seq=%lu)\n", (unsigned long)_relSeq);
  }
}

// ---------------------------------------------------------------------------
// M3 — SCHEMA (PROTOCOL.md §6.6)
// ---------------------------------------------------------------------------

// Assembled directly into _relBuf + 12: that buffer has to hold the whole packet anyway, so a
// second 1188-byte stack local plus a 1 KB memcpy would buy nothing on a call chain that is
// already loop -> update -> pumpReceive -> handleClaim -> sendSchema.
void AltCtrlDevice::sendSchema() {
  if (!_udpOpen || !_claimed) return;

  char* out = (char*)(_relBuf + ALTCTRL_HEADER_SIZE);
  const int cap = (int)(ALTCTRL_MAX_PACKET - ALTCTRL_HEADER_SIZE);   // 1188
  int off = 0;

  const uint32_t hash = schemaHash();

  bool ok = altctrlAppend(out, cap, &off,
                          "{\"deviceId\":\"%s\",\"role\":\"%s\",\"schemaHash\":\"0x%08X\","
                          "\"inputs\":[",
                          _deviceId, _role, (unsigned)hash);

  for (int i = 0; i < _inputCount && ok; ++i) {
    // `unit` is the only free-form text that ends up verbatim in this JSON (`name` is already
    // restricted to [A-Za-z0-9_] by addInput()). Defence in depth, same as M2 D13.
    char unit[ALTCTRL_MAX_UNIT_LEN + 1];
    altctrlSanitizeLabel(unit, sizeof(unit), _inputs[i].unit);

    ok = altctrlAppend(out, cap, &off,
                       "%s{\"name\":\"%s\",\"type\":\"%s\",\"rate\":%u,"
                       "\"min\":%.6f,\"max\":%.6f,\"unit\":\"%s\"}",
                       i > 0 ? "," : "",
                       _inputs[i].name, altctrlTypeName(_inputs[i].type),
                       (unsigned)_inputs[i].rateHz,
                       (double)altctrlSafeDisplayValue(_inputs[i].minValue),
                       (double)altctrlSafeDisplayValue(_inputs[i].maxValue),
                       unit);
  }

  if (ok) ok = altctrlAppend(out, cap, &off, "],\"outputs\":[");

  for (int i = 0; i < _outputCount && ok; ++i) {
    ok = altctrlAppend(out, cap, &off, "%s{\"name\":\"%s\",\"type\":\"%s\"}",
                       i > 0 ? "," : "",
                       _outputs[i].name, altctrlTypeName(_outputs[i].type));
  }

  if (ok) ok = altctrlAppend(out, cap, &off, "]}");

  if (!ok) {
    // Never send half a JSON object — see altctrlAppend().
    if (_debug) {
      Serial.printf("[AltCtrl] SCHEMA too large (%d inputs / %d outputs), not sent\n",
                    _inputCount, _outputCount);
    }
    return;
  }

  sendReliable(ALTCTRL_MSG_SCHEMA, _sessionId, off, _ownerIp, _ownerPort);

  if (_debug) {
    Serial.printf("[AltCtrl] SCHEMA -> %u.%u.%u.%u:%u (len=%d, hash=0x%08X, in=%d out=%d)\n",
                  (unsigned)_ownerIp[0], (unsigned)_ownerIp[1],
                  (unsigned)_ownerIp[2], (unsigned)_ownerIp[3], (unsigned)_ownerPort,
                  ALTCTRL_HEADER_SIZE + off, (unsigned)hash, _inputCount, _outputCount);
  }
}

// ---------------------------------------------------------------------------
// M3 — INPUT (PROTOCOL.md §7.1 / §7.2)
// ---------------------------------------------------------------------------

// Full update, every declared input, in declaration order, packed tightly with NO alignment
// padding, all little-endian. Returns the byte count, or -1 when it would not fit.
int AltCtrlDevice::packInputPayload(uint8_t* dst, int cap) {
  int need = 4;
  for (int i = 0; i < _inputCount; ++i) {
    need += (int)altctrlTypeSize(_inputs[i].type);
  }
  // 32 fields x 4 B = 132 B, far below 1188 — this is a structural guard, not a live risk.
  if (need > cap) return -1;

  const uint32_t hash = schemaHash();
  memcpy(dst, &hash, 4);                       // raw uint32 LE (§7.1); ESP32 needs no swap

  int off = 4;
  for (int i = 0; i < _inputCount; ++i) {
    const AltCtrlValue& v = _inputValues[i];
    switch (_inputs[i].type) {
      case ALTCTRL_U8:   { uint8_t  x = (uint8_t)v.u;  memcpy(dst + off, &x, 1); off += 1; break; }
      case ALTCTRL_I8:   { int8_t   x = (int8_t)v.i;   memcpy(dst + off, &x, 1); off += 1; break; }
      case ALTCTRL_U16:  { uint16_t x = (uint16_t)v.u; memcpy(dst + off, &x, 2); off += 2; break; }
      case ALTCTRL_I16:  { int16_t  x = (int16_t)v.i;  memcpy(dst + off, &x, 2); off += 2; break; }
      case ALTCTRL_U32:  { uint32_t x = v.u;           memcpy(dst + off, &x, 4); off += 4; break; }
      case ALTCTRL_I32:  { int32_t  x = v.i;           memcpy(dst + off, &x, 4); off += 4; break; }
      case ALTCTRL_F32:  { float    x = v.f;           memcpy(dst + off, &x, 4); off += 4; break; }
      case ALTCTRL_BOOL: {
        // A press that was already released again still goes out once (see _boolLatch).
        const bool latched = (_boolLatch & (1u << i)) != 0u;
        uint8_t x = (v.b || latched) ? 1 : 0;
        memcpy(dst + off, &x, 1); off += 1; break;
      }
      default:           break;                // unreachable: addInput() rejects unknown types
    }
  }
  return off;
}

void AltCtrlDevice::sendInput() {
  if (!_udpOpen || !_claimed || _inputCount == 0) return;

  uint8_t* payload = _txBuf + ALTCTRL_HEADER_SIZE;
  const int n = packInputPayload(payload, (int)(ALTCTRL_MAX_PACKET - ALTCTRL_HEADER_SIZE));
  if (n < 0) {
    if (_debug && logThrottled(millis())) {
      Serial.println("[AltCtrl] INPUT payload does not fit in one datagram, skipped");
    }
    return;
  }

  // flags = 0: binary, not JSON, never RELIABLE (§7).
  //
  // _dataSeq belongs to the ENDPOINT, not to the session (§4.1), so it is deliberately NOT
  // reset in beginSession(). A rebooted device restarts it at 1, and Unity builds a fresh
  // binding for every session whose "last seq" starts out unset, so that low value is never
  // mistaken for a stale packet.
  altctrlWriteHeader(_txBuf, ALTCTRL_MSG_INPUT, _dataSeq++, _sessionId, ALTCTRL_FLAG_NONE);
  _udp.beginPacket(_ownerIp, _ownerPort);
  _udp.write(_txBuf, (size_t)(ALTCTRL_HEADER_SIZE + n));
  _udp.endPacket();

  _boolLatch = 0;                              // every latched press has now been on the wire
  _inputTxCount++;

  // One line per packet would drown the serial monitor; summarise roughly every 5 seconds.
  if (_debug && _inputRateHz > 0 &&
      (_inputTxCount % ((uint32_t)_inputRateHz * 5u)) == 0u) {
    Serial.printf("[AltCtrl] INPUT tx=%lu seq=%lu rate=%uHz\n",
                  (unsigned long)_inputTxCount, (unsigned long)(_dataSeq - 1u),
                  (unsigned)_inputRateHz);
  }
}

// ---------------------------------------------------------------------------
// M4 — OUTPUT (PROTOCOL.md §7.1 / §7.2, downlink)
// ---------------------------------------------------------------------------

void AltCtrlDevice::handleOutput(const uint8_t* payload, int payloadLen, uint32_t seq) {
  // A device with no declared outputs is never sent one; if it is, there is nothing to decode.
  if (_outputCount == 0) return;

  int need = 4;
  for (int i = 0; i < _outputCount; ++i) {
    need += (int)altctrlTypeSize(_outputs[i].type);
  }
  if (payloadLen != need) {
    if (_debug && logThrottled(millis())) {
      Serial.printf("[AltCtrl] OUTPUT dropped: %d byte payload, expected %d\n",
                    payloadLen, need);
    }
    return;
  }

  // §7.1: the leading hash is what stops a stale sender's field offsets from being
  // reinterpreted against a schema this device no longer has.
  uint32_t hash = 0;
  memcpy(&hash, payload, 4);
  if (hash != schemaHash()) {
    if (_debug && logThrottled(millis())) {
      Serial.printf("[AltCtrl] OUTPUT dropped: schemaHash 0x%08lX != 0x%08lX\n",
                    (unsigned long)hash, (unsigned long)schemaHash());
    }
    return;
  }

  // §4.1, data domain: accept only a strictly newer seq. Signed arithmetic on the difference
  // handles uint32 wraparound by itself. OUTPUT is droppable, so an out-of-order packet is
  // simply discarded — the sender resends the full state at least every 250 ms.
  const bool firstOfSession = !_hasOutputSeq;
  if (!firstOfSession && (int32_t)(seq - _lastOutputSeq) <= 0) return;
  _hasOutputSeq  = true;
  _lastOutputSeq = seq;

  if (_debug && firstOfSession) {
    Serial.printf("[AltCtrl] OUTPUT stream open (seq=%lu, %d field(s))\n",
                  (unsigned long)seq, _outputCount);
  }

  int off = 4;
  for (int i = 0; i < _outputCount; ++i) {
    AltCtrlValue v;
    v.type = _outputs[i].type;
    v.u    = 0;              // clear the whole union first, so the compare below is exact

    switch (_outputs[i].type) {
      case ALTCTRL_U8:   { uint8_t  x; memcpy(&x, payload + off, 1); v.u = x;        off += 1; break; }
      case ALTCTRL_I8:   { int8_t   x; memcpy(&x, payload + off, 1); v.i = x;        off += 1; break; }
      case ALTCTRL_U16:  { uint16_t x; memcpy(&x, payload + off, 2); v.u = x;        off += 2; break; }
      case ALTCTRL_I16:  { int16_t  x; memcpy(&x, payload + off, 2); v.i = x;        off += 2; break; }
      case ALTCTRL_U32:  { uint32_t x; memcpy(&x, payload + off, 4); v.u = x;        off += 4; break; }
      case ALTCTRL_I32:  { int32_t  x; memcpy(&x, payload + off, 4); v.i = x;        off += 4; break; }
      case ALTCTRL_F32:  { float    x; memcpy(&x, payload + off, 4); v.f = x;        off += 4; break; }
      case ALTCTRL_BOOL: { uint8_t  x; memcpy(&x, payload + off, 1); v.b = (x != 0); off += 1; break; }
      default:           return;      // unreachable: addOutput() rejects unknown types
    }

    // Every value was written through the union after zeroing it, so one word compares them
    // all — including f32, bit for bit, which is what "did this change" should mean for a
    // value that is retransmitted verbatim every 250 ms.
    const bool changed = firstOfSession || _outputValues[i].u != v.u;
    _outputValues[i] = v;

    if (changed && _outputHandler != NULL) {
      _outputHandler(_outputs[i].name, v);
    }
  }
}

// ---------------------------------------------------------------------------
// uplink values — written here, transmitted by update()'s INPUT tick
// ---------------------------------------------------------------------------

void AltCtrlDevice::set(int inputIndex, float value) {
  if (inputIndex < 0 || inputIndex >= _inputCount) return;
  AltCtrlValue& v = _inputValues[inputIndex];
  v.type = _inputs[inputIndex].type;
  switch (v.type) {
    case ALTCTRL_F32:  v.f = value; break;
    case ALTCTRL_BOOL: v.b = (value != 0.0f); break;
    case ALTCTRL_U8:
    case ALTCTRL_U16:
    case ALTCTRL_U32:  v.u = (uint32_t)(value < 0.0f ? 0.0f : value); break;
    default:           v.i = (int32_t)value; break;
  }
  if (v.type == ALTCTRL_BOOL && v.b) _boolLatch |= (1u << inputIndex);
  // set() ONLY writes the value cache; it NEVER sends. update()'s INPUT tick takes a full
  // snapshot at the declared rate (§7.1), so a sketch cannot flood the network no matter how
  // often it calls set(), and set() is legal while unclaimed (it just writes the cache).
  // There is deliberately no dirty flag: a full-update packet does not look at one.
}

void AltCtrlDevice::set(int inputIndex, int32_t value) {
  if (inputIndex < 0 || inputIndex >= _inputCount) return;
  AltCtrlValue& v = _inputValues[inputIndex];
  v.type = _inputs[inputIndex].type;
  switch (v.type) {
    case ALTCTRL_F32:  v.f = (float)value; break;
    case ALTCTRL_BOOL: v.b = (value != 0); break;
    case ALTCTRL_U8:
    case ALTCTRL_U16:
    case ALTCTRL_U32:  v.u = (uint32_t)(value < 0 ? 0 : value); break;
    default:           v.i = value; break;
  }
  if (v.type == ALTCTRL_BOOL && v.b) _boolLatch |= (1u << inputIndex);
  // set() ONLY writes the value cache; it NEVER sends. update()'s INPUT tick takes a full
  // snapshot at the declared rate (§7.1), so a sketch cannot flood the network no matter how
  // often it calls set(), and set() is legal while unclaimed (it just writes the cache).
  // There is deliberately no dirty flag: a full-update packet does not look at one.
}

void AltCtrlDevice::set(int inputIndex, bool value) {
  if (inputIndex < 0 || inputIndex >= _inputCount) return;
  AltCtrlValue& v = _inputValues[inputIndex];
  v.type = _inputs[inputIndex].type;
  switch (v.type) {
    case ALTCTRL_F32:  v.f = value ? 1.0f : 0.0f; break;
    case ALTCTRL_BOOL: v.b = value; break;
    default:           v.u = value ? 1u : 0u; break;
  }
  if (v.type == ALTCTRL_BOOL && v.b) _boolLatch |= (1u << inputIndex);
  // set() ONLY writes the value cache; it NEVER sends. update()'s INPUT tick takes a full
  // snapshot at the declared rate (§7.1), so a sketch cannot flood the network no matter how
  // often it calls set(), and set() is legal while unclaimed (it just writes the cache).
  // There is deliberately no dirty flag: a full-update packet does not look at one.
}

// Wraps rather than saturates: a counter is read as a difference, and the difference across a
// wrap is still right as long as Unity sees at least one packet per half range (AltCtrlCounter).
// Accumulated in the 32-bit cache; packInputPayload() truncates u8/u16/i8/i16 to wire width.
void AltCtrlDevice::add(int inputIndex, int32_t delta) {
  if (inputIndex < 0 || inputIndex >= _inputCount) return;
  AltCtrlValue& v = _inputValues[inputIndex];
  v.type = _inputs[inputIndex].type;
  switch (v.type) {
    case ALTCTRL_F32:  v.f += (float)delta; break;
    case ALTCTRL_BOOL: break;                  // not a counter; use set()
    default:           v.u += (uint32_t)delta; break;   // unsigned add: wraps, never UB
  }
}

void AltCtrlDevice::add(const char* name, int32_t delta) { add(findInput(name), delta); }

void AltCtrlDevice::set(const char* name, float value)   { set(findInput(name), value); }
void AltCtrlDevice::set(const char* name, int32_t value) { set(findInput(name), value); }
void AltCtrlDevice::set(const char* name, bool value)    { set(findInput(name), value); }

// ---------------------------------------------------------------------------
// downlink - M4
// ---------------------------------------------------------------------------

void AltCtrlDevice::onOutput(AltCtrlOutputHandler handler) {
  // Registering late is fine: values already received stay in _outputValues, and the next
  // session's first OUTPUT re-announces every field anyway.
  _outputHandler = handler;
}

// ---------------------------------------------------------------------------
// status
// ---------------------------------------------------------------------------

bool        AltCtrlDevice::isWifiConnected() const { return WiFi.status() == WL_CONNECTED; }
bool        AltCtrlDevice::isClaimed()       const { return _claimed; }
const char* AltCtrlDevice::deviceId()        const { return _deviceId; }
const char* AltCtrlDevice::role()            const { return _role; }
IPAddress   AltCtrlDevice::localIP()         const { return WiFi.localIP(); }
IPAddress   AltCtrlDevice::broadcastIP()     const { return _broadcast; }
// 0 while idle; the device-generated session id while claimed.
uint16_t    AltCtrlDevice::sessionId()       const { return _sessionId; }
