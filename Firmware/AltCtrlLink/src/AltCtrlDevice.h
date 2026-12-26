#pragma once
//
// AltCtrlLink — WiFi (UDP) link between alt-ctrl hardware and Unity.
// Wire protocol: /PROTOCOL.md (protocol v1).
//
// The PUBLIC API below is the v1 surface. Existing signatures never change within v1; wire-neutral
// helpers may be added (add(), 0.5.1). Everything not yet implemented is a no-op /
// default-return marked with a TODO in the .cpp.
//
// Implemented today (M1): WiFi connect + reconnect, ANNOUNCE broadcast at 1 Hz,
//                         schema declaration storage, RX drain.
// Implemented (M2): CLAIM / ACK / BUSY / RELEASE / HEARTBEAT exclusive sessions —
//                   owner endpoint tracking, random non-zero session id, 500 ms
//                   heartbeat, 2500 ms peer-heartbeat timeout, control-domain dedup.
// Implemented (M3): SCHEMA + INPUT — a RELIABLE SCHEMA sent right after every successful
//                   CLAIM ACK (device-side retransmit: 200 ms x 5, same seq, RETRANSMIT bit),
//                   and a full-update binary INPUT stream at max(declared rate) Hz.
// Implemented (M4): OUTPUT — the binary downlink decoded, filtered by the §4.1 monotonic
//                   rule, cached, and delivered to onOutput() on change.
//
#include <Arduino.h>
#include <WiFi.h>
#include <WiFiUdp.h>
#include "AltCtrlProtocol.h"
#include "AltCtrlJson.h"

// One remembered (source endpoint, msgType, seq) triple plus the ACK that was sent for it
// (PROTOCOL.md §4.1). Recorded for RELIABLE control messages ONLY — see the note on
// _dedup below. `used` distinguishes a never-written slot from a stale one.
struct AltCtrlDedupEntry {
  uint32_t ip;
  uint32_t seq;
  uint32_t atMs;
  uint16_t port;
  uint16_t ackJsonSession;
  uint16_t ackHeaderSession;
  uint8_t  msgType;
  bool     ok;
  bool     used;
};

// A single schema-typed value. Used by the M3/M4 data path.
struct AltCtrlValue {
  AltCtrlType type;
  union {
    int32_t  i;
    uint32_t u;
    float    f;
    bool     b;
  };

  float   asFloat() const;
  int32_t asInt()   const;
  bool    asBool()  const;
};

// Called when Unity sends an OUTPUT value that DIFFERS from the one currently held, plus once
// per field on the first OUTPUT of each session (so a sketch always learns the full state).
// Runs inside update(), on the Arduino loop task -- it is safe to touch hardware from it, and it
// must return promptly: the UDP receive queue is not being drained while it runs.
typedef void (*AltCtrlOutputHandler)(const char* name, const AltCtrlValue& value);

// One declared schema field. rateHz / minValue / maxValue / unit are display
// metadata only and deliberately do NOT participate in the schema hash
// (PROTOCOL.md §7.3).
struct AltCtrlFieldDecl {
  char        name[ALTCTRL_MAX_NAME_LEN + 1];
  AltCtrlType type;
  uint16_t    rateHz;
  float       minValue;
  float       maxValue;
  char        unit[ALTCTRL_MAX_UNIT_LEN + 1];
};

class AltCtrlDevice {
public:
  AltCtrlDevice();

  // ---- configuration (call before begin) ----
  void setRole(const char* role);                 // required. baked-in matching identity
  void setName(const char* friendlyName);         // optional display name
  void setFirmwareVersion(const char* version);   // optional, defaults "0.1.0"

  // ---- schema declaration (stored in M1, transmitted in M3/M4) ----
  // Returns the field index, or -1 if the table is full / the name is invalid.
  int  addInput (const char* name, AltCtrlType type, uint16_t rateHz = 60,
                 float minValue = 0.0f, float maxValue = 0.0f, const char* unit = "");
  int  addOutput(const char* name, AltCtrlType type);

  // ---- lifecycle ----
  bool begin(const char* ssid, const char* password, uint32_t connectTimeoutMs = 20000);
  void update();                                  // MUST be called every loop()

  // ---- uplink values (M3; no-op in M1) ----
  void set(const char* name, float value);
  void set(const char* name, int32_t value);
  void set(const char* name, bool value);
  void set(int inputIndex, float value);
  void set(int inputIndex, int32_t value);
  void set(int inputIndex, bool value);

  // INPUT is a periodic latest-value snapshot, so anything that happens BETWEEN two packets —
  // or inside a lost packet — is invisible to Unity. Two mitigations:
  //   * bool inputs latch: a set(true) is held until at least one INPUT packet has carried it,
  //     so a tap shorter than one send period still shows up (it can still be lost on the air).
  //   * add() accumulates into an integer input instead of overwriting it. Declare a counter
  //     (u32/i32, or a smaller type that wraps) and add(1) per press / add(step) per encoder
  //     detent; Unity reads the difference (AltCtrlCounter), which survives both short events
  //     and dropped packets. Integer types wrap modulo their wire width; f32 adds; bool ignores.
  void add(const char* name, int32_t delta);
  void add(int inputIndex, int32_t delta);

  // ---- downlink (M4) ----
  void onOutput(AltCtrlOutputHandler handler);

  // ---- status ----
  bool        isWifiConnected() const;
  bool        isClaimed() const;                  // true between a successful CLAIM and release
  const char* deviceId() const;                   // "A4:CF:12:34:56:78"
  const char* role() const;
  IPAddress   localIP() const;
  IPAddress   broadcastIP() const;
  uint16_t    sessionId() const;                  // 0 while idle; the live session id while claimed

  // ---- schema introspection ----
  int      inputCount()  const { return _inputCount; }
  int      outputCount() const { return _outputCount; }
  uint32_t schemaHash();                          // FNV-1a over the canonical string (PROTOCOL.md §7.3)

  void setDebug(bool enabled);                    // Serial logging on/off (default true)

private:
  void onWifiUp();                                // (re)compute broadcast + (re)open the UDP socket
  bool openUdp();                                 // stop + begin; updates _udpOpen
  void sendAnnounce();
  void pumpReceive();                             // drain the RX queue so lwIP buffers do not fill
  int  findInput(const char* name) const;
  int  findOutput(const char* name) const;
  static void copyTruncated(char* dst, size_t dstSize, const char* src,
                            const char* what, bool debug);

  // ---- M2: session handling (PROTOCOL.md §4.4, §6.2-§6.7) ----
  void handleClaim    (const uint8_t* payload, int payloadLen, uint32_t seq,
                       const IPAddress& from, uint16_t fromPort);
  void handleRelease  (const uint8_t* payload, int payloadLen, uint32_t seq,
                       const IPAddress& from, uint16_t fromPort);
  void handleHeartbeat(const uint8_t* payload, int payloadLen,
                       const IPAddress& from, uint16_t fromPort);

  void sendAck (const IPAddress& to, uint16_t port, uint8_t ackType, uint32_t ackSeq,
                bool ok, uint16_t jsonSessionId, uint16_t headerSessionId, const char* msg);
  void sendBusy(const IPAddress& to, uint16_t port, uint32_t ackSeq);
  void sendHeartbeat();

  void beginSession(const IPAddress& from, uint16_t port, const char* claimer);
  void endSession(const char* reason);            // -> IDLE, clears owner/session, logs
  bool sessionMatches(uint16_t hdrSession, const IPAddress& from, uint16_t port) const;

  int  dedupFind(uint32_t ip, uint16_t port, uint8_t msgType, uint32_t seq, uint32_t nowMs) const;
  void dedupRecord(uint32_t ip, uint16_t port, uint8_t msgType, uint32_t seq, uint32_t nowMs,
                   bool ok, uint16_t ackJsonSession, uint16_t ackHeaderSession);

  // ---- M3: SCHEMA (§6.6) + INPUT (§7) ----
  // Effective stream rate = max(declared rate of every input), capped at
  // ALTCTRL_INPUT_MAX_RATE_HZ; 0 means "this device sends no INPUT". v1 has no partial
  // updates, so there is exactly ONE input stream per device — see the note added to §7.1.
  void recomputeInputRate();

  // Writes the SCHEMA JSON straight into _relBuf + ALTCTRL_HEADER_SIZE and hands it to
  // sendReliable(). No large stack local on purpose: the call chain is already
  // loop -> update -> pumpReceive -> handleClaim -> sendSchema.
  void sendSchema();

  void sendInput();

  // Packs the full INPUT payload (4-byte schemaHash + every input value in declaration order,
  // no padding, §7.1). Returns the number of bytes written, or -1 when cap is too small.
  int  packInputPayload(uint8_t* dst, int cap);

  // ---- M4: OUTPUT (§7.1, downlink) ----
  // Decodes one OUTPUT payload into _outputValues and fires _outputHandler for the fields that
  // changed. Caller has already checked the session id (§4.2).
  void handleOutput(const uint8_t* payload, int payloadLen, uint32_t seq);

  // The device-side sender-retransmit slot (PROTOCOL.md §4.3). The payload MUST already sit in
  // _relBuf + ALTCTRL_HEADER_SIZE; this only fills in the header, records the slot and sends
  // the first copy.
  void sendReliable(uint8_t msgType, uint16_t sessionId, int payloadLen,
                    const IPAddress& to, uint16_t port);
  void tickReliable(uint32_t nowMs);

  // Clears the pending reliable slot when the matching ACK arrives.
  void handleAck(const uint8_t* payload, int payloadLen);

  // Keeps 0x20-0x7E except '"' and '\'; everything else becomes '_'. Always NUL-terminated,
  // never overflows, truncates to dstSize-1. ANNOUNCE embeds _owner verbatim, so this is what
  // keeps that JSON legal no matter what a client on the LAN sends as `claimer`.
  static void altctrlSanitizeLabel(char* dst, size_t dstSize, const char* src);

  bool logThrottled(uint32_t nowMs);              // true at most once a second; rate-limits RX noise

  // --- identity / config (all fixed buffers: "limit + 1", never String) ---
  char _deviceId[ALTCTRL_MAX_DEVICEID_LEN + 1];   // 18
  char _role    [ALTCTRL_MAX_ROLE_LEN     + 1];   // 25
  char _name    [ALTCTRL_MAX_LABEL_LEN    + 1];   // 25
  char _fw      [ALTCTRL_MAX_FW_LEN       + 1];   // 16
  char _owner   [ALTCTRL_MAX_LABEL_LEN    + 1];   // 25 (M2: the claimer's label)

  // Credentials are COPIED, never referenced: update() reconnects seconds or
  // hours later, long after a caller-supplied buffer may have gone out of scope.
  char _ssid[ALTCTRL_MAX_SSID_LEN + 1];           // 33
  char _pass[ALTCTRL_MAX_PASS_LEN + 1];           // 65

  // --- networking ---
  WiFiUDP   _udp;
  IPAddress _broadcast;
  IPAddress _localIp;                             // the address _broadcast / the socket were built for
  bool      _udpOpen;
  bool      _wifiWasConnected;
  uint32_t  _lastWifiRetryMs;
  uint32_t  _lastUdpRetryMs;                      // a failed bind is retried while WiFi stays up
  uint32_t  _lastAnnounceMs;

  // --- protocol state ---
  uint32_t _controlSeq;                           // control domain, msgType 0x01-0x0F
  uint32_t _dataSeq;                              // data domain, msgType 0x10+ (M3/M4)
  uint16_t _sessionId;                            // 0 while idle
  bool     _claimed;

  // --- M2 session state ---
  // The owner endpoint doubles as the reply target and as the identity that decides
  // "same claimer" vs "somebody else" (PROTOCOL.md §2.2 / §6.2). Never trust the payload
  // for an address.
  IPAddress _ownerIp;
  uint16_t  _ownerPort;
  uint32_t  _lastPeerHeartbeatMs;                 // base for the 2500 ms session timeout
  uint32_t  _lastHeartbeatSentMs;
  uint16_t  _lastSessionId;                       // never re-issue the previous id back to back
  uint32_t  _heartbeatRxCount;
  uint32_t  _heartbeatTxCount;
  uint32_t  _lastRxWarnMs;                        // rate limit for rejected-packet chatter

  // Control-domain dedup ring (PROTOCOL.md §4.1). RELIABLE inbound control messages ONLY:
  // HEARTBEAT runs at 2 Hz with a fresh seq every time, so recording it would flush all 8
  // slots every 4 s and a late CLAIM retransmit would then be mistaken for a NEW claim —
  // re-rolling the session id and kicking the current owner out. Entries survive the end of
  // a session on purpose: the table is keyed by endpoint, not by session.
  AltCtrlDedupEntry _dedup[ALTCTRL_DEDUP_SLOTS];
  uint8_t           _dedupNext;

  // --- M3: INPUT pacing (PROTOCOL.md §7.1 note) ---
  // Microseconds, not milliseconds: 1000 / 60 truncates to 16 ms and would stream at 62.5 Hz.
  // 1e6 / 60 = 16666 us is within 0.01 % of the declared rate. micros() wraps every ~71.6 min;
  // the unsigned-subtraction compares in update() handle that like the millis() ones.
  uint32_t _lastInputUs;
  uint16_t _inputRateHz;                          // max(declared rate), capped at 100
  uint32_t _inputPeriodUs;                        // 0 = do not send INPUT
  uint32_t _inputTxCount;

  // Bit i set = bool input i was set(true) since the last INPUT packet went out. OR-ed into
  // that packet, then cleared — see add()/set() in the public section.
  uint32_t _boolLatch;
  static_assert(ALTCTRL_MAX_INPUTS <= 32, "_boolLatch holds one bit per input");

  // --- M3: device-side reliable send slot (PROTOCOL.md §4.3) ---
  // v1's only RELIABLE device->Unity message is SCHEMA, so ONE slot is enough. Before adding a
  // second reliable message someone must first decide what happens to the older one — do not
  // silently grow this into an array.
  bool      _relPending;
  uint8_t   _relType;                             // today this can only be ALTCTRL_MSG_SCHEMA
  uint32_t  _relSeq;
  uint16_t  _relLen;                              // total length INCLUDING the 12-byte header
  uint8_t   _relRetries;
  uint32_t  _relNextMs;
  IPAddress _relToIp;
  uint16_t  _relToPort;
  uint8_t   _relBuf[ALTCTRL_MAX_PACKET];          // the assembled packet; a retransmit is
                                                  // byte-identical apart from the RETRANSMIT bit

  // --- schema ---
  AltCtrlFieldDecl _inputs [ALTCTRL_MAX_INPUTS];
  AltCtrlFieldDecl _outputs[ALTCTRL_MAX_OUTPUTS];
  AltCtrlValue     _inputValues [ALTCTRL_MAX_INPUTS];
  AltCtrlValue     _outputValues[ALTCTRL_MAX_OUTPUTS];
  int              _inputCount;
  int              _outputCount;
  uint32_t         _schemaHash;
  bool             _schemaHashDirty;

  AltCtrlOutputHandler _outputHandler;

  // --- M4: OUTPUT receive state (PROTOCOL.md §4.1) ---
  // RESET BY beginSession(). Unlike the device's own _dataSeq, this filter must start over for
  // every session: the next owner is a different Unity endpoint whose data counter is unrelated
  // to the last one's, and a lower starting value would otherwise be rejected forever.
  bool     _hasOutputSeq;
  uint32_t _lastOutputSeq;

  // --- buffers ---
  uint8_t _txBuf[ALTCTRL_MAX_PACKET];
  uint8_t _rxBuf[ALTCTRL_MAX_PACKET];

  bool _debug;
};
