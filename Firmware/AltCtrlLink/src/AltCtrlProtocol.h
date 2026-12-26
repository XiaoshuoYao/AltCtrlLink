#pragma once
// Source of truth: /PROTOCOL.md §8 — keep these constants in sync.
// (Changing any timing constant here REQUIRES the identical change in PROTOCOL.md §8
//  and in Packages/com.altctrl.link/Runtime/Protocol/AltCtrlProtocol.cs)

#include <Arduino.h>
#include <string.h>

#define ALTCTRL_PROTOCOL_VERSION 1
#define ALTCTRL_PORT             47600
#define ALTCTRL_HEADER_SIZE      12
#define ALTCTRL_MAX_PACKET       1200

// ---- timing (PROTOCOL.md §8) ----
#define ALTCTRL_ANNOUNCE_INTERVAL_MS  1000
#define ALTCTRL_HEARTBEAT_INTERVAL_MS 500
#define ALTCTRL_SESSION_TIMEOUT_MS    2500
#define ALTCTRL_CONTROL_RETRY_MS      200
#define ALTCTRL_CONTROL_MAX_RETRIES   5
#define ALTCTRL_INPUT_MAX_RATE_HZ     100   // §8 table; ceiling for each input's declared rate
#define ALTCTRL_WIFI_RETRY_MS         5000

// Device-local, not on the wire (so not in §8): how often a failed UDP bind is retried while
// WiFi itself stays connected.
#define ALTCTRL_UDP_RETRY_MS          1000

// ---- limits (PROTOCOL.md §9) ----
// NOTE: two DISTINCT length groups, do not conflate them.
//   ALTCTRL_MAX_NAME_LEN  -> schema field names (input/output)
//   ALTCTRL_MAX_ROLE_LEN / MAX_LABEL_LEN -> role string / friendly device name
// Every buffer for these strings is declared as "limit + 1" (room for the NUL).
#define ALTCTRL_MAX_INPUTS       32
#define ALTCTRL_MAX_OUTPUTS      32
#define ALTCTRL_MAX_NAME_LEN     16   // schema field name (input/output)
#define ALTCTRL_MAX_ROLE_LEN     24   // role string
#define ALTCTRL_MAX_LABEL_LEN    24   // friendly device name
#define ALTCTRL_MAX_FW_LEN       15   // firmware version string
#define ALTCTRL_MAX_DEVICEID_LEN 17   // "AA:BB:CC:DD:EE:FF"
#define ALTCTRL_MAX_UNIT_LEN     7    // display unit string (schema only)
#define ALTCTRL_MAX_SSID_LEN     32   // IEEE 802.11 SSID
#define ALTCTRL_MAX_PASS_LEN     64   // WPA2 PSK passphrase

// ---- control-domain dedup (PROTOCOL.md §4.1) ----
// Implementation-local; NOT part of the §8 timing table, so these two may be tuned without
// touching PROTOCOL.md or the C# constants.
#define ALTCTRL_DEDUP_SLOTS  8       // "the last 8 recorded triples"
#define ALTCTRL_DEDUP_TTL_MS 3000    // > the ~1.2 s retransmit window (§4.3); see the M2 plan D7

// ---- schemaHash: FNV-1a 32 (PROTOCOL.md §7.3) ----
#define ALTCTRL_FNV_OFFSET_BASIS 0x811C9DC5UL
#define ALTCTRL_FNV_PRIME        0x01000193UL

enum AltCtrlMsgType : uint8_t {
  ALTCTRL_MSG_ANNOUNCE  = 0x01,
  ALTCTRL_MSG_CLAIM     = 0x02,
  ALTCTRL_MSG_ACK       = 0x03,
  ALTCTRL_MSG_BUSY      = 0x04,
  ALTCTRL_MSG_RELEASE   = 0x05,
  ALTCTRL_MSG_SCHEMA    = 0x06,
  ALTCTRL_MSG_HEARTBEAT = 0x08,
  ALTCTRL_MSG_INPUT     = 0x10,
  ALTCTRL_MSG_OUTPUT    = 0x11
};

enum AltCtrlFlags : uint8_t {
  ALTCTRL_FLAG_NONE       = 0,
  ALTCTRL_FLAG_RELIABLE   = 1 << 0,
  ALTCTRL_FLAG_JSON       = 1 << 1,
  ALTCTRL_FLAG_RETRANSMIT = 1 << 2
};

// Type codes MUST match PROTOCOL.md §7.2 and the C# enum AltCtrlValueType.
enum AltCtrlType : uint8_t {
  ALTCTRL_U8 = 1,
  ALTCTRL_I8 = 2,
  ALTCTRL_U16 = 3,
  ALTCTRL_I16 = 4,
  ALTCTRL_U32 = 5,
  ALTCTRL_I32 = 6,
  ALTCTRL_F32 = 7,
  ALTCTRL_BOOL = 8
};

// Wire size of a packed value of the given type (PROTOCOL.md §7.2). 0 for unknown types.
inline uint8_t altctrlTypeSize(AltCtrlType type) {
  switch (type) {
    case ALTCTRL_U8:
    case ALTCTRL_I8:
    case ALTCTRL_BOOL: return 1;
    case ALTCTRL_U16:
    case ALTCTRL_I16:  return 2;
    case ALTCTRL_U32:
    case ALTCTRL_I32:
    case ALTCTRL_F32:  return 4;
    default:           return 0;
  }
}

// Short type name used in the SCHEMA JSON (PROTOCOL.md §7.2).
inline const char* altctrlTypeName(AltCtrlType type) {
  switch (type) {
    case ALTCTRL_U8:   return "u8";
    case ALTCTRL_I8:   return "i8";
    case ALTCTRL_U16:  return "u16";
    case ALTCTRL_I16:  return "i16";
    case ALTCTRL_U32:  return "u32";
    case ALTCTRL_I32:  return "i32";
    case ALTCTRL_F32:  return "f32";
    case ALTCTRL_BOOL: return "bool";
    default:           return "?";
  }
}

// constexpr needs relaxed rules (loops, locals) to be usable here; those arrived in C++14.
// arduino-esp32 3.x compiles as gnu++17, but 2.x is gnu++11 - stay compatible with both.
#if __cplusplus >= 201402L
  #define ALTCTRL_CONSTEXPR14 constexpr
#else
  #define ALTCTRL_CONSTEXPR14 inline
#endif

// FNV-1a 32-bit, one byte at a time (PROTOCOL.md §7.3).
// Feed the canonical schema string; uint32 wraps naturally.
ALTCTRL_CONSTEXPR14 uint32_t altctrlFnv1a(const char* data, size_t len,
                                          uint32_t seed = ALTCTRL_FNV_OFFSET_BASIS) {
  uint32_t hash = seed;
  for (size_t i = 0; i < len; ++i) {
    hash ^= (uint8_t)data[i];
    hash *= ALTCTRL_FNV_PRIME;
  }
  return hash;
}

ALTCTRL_CONSTEXPR14 size_t altctrlStrLen(const char* s) {
  size_t n = 0;
  while (s[n] != '\0') ++n;
  return n;
}

// The schema hash is the one value that must agree byte-for-byte between the firmware, the
// Unity package and PROTOCOL.md. Where the toolchain allows it, prove the agreement at compile
// time against the published test vectors (PROTOCOL.md §7.3) instead of trusting a comment.
#define ALTCTRL_HASH_VECTOR_1 "steering_wheel|angle:7,button:8|led:1"
#define ALTCTRL_HASH_VECTOR_2 "test_device||"

#if __cplusplus >= 201402L
static_assert(altctrlFnv1a(ALTCTRL_HASH_VECTOR_1, altctrlStrLen(ALTCTRL_HASH_VECTOR_1)) == 0x0AE8757CUL,
              "schemaHash mismatch vs the test vector in PROTOCOL.md 7.3");
static_assert(altctrlFnv1a(ALTCTRL_HASH_VECTOR_2, altctrlStrLen(ALTCTRL_HASH_VECTOR_2)) == 0xC06C63E8UL,
              "schemaHash mismatch vs the test vector in PROTOCOL.md 7.3");
#endif

static_assert(ALTCTRL_HEADER_SIZE == 12, "the v1 header is fixed at 12 bytes (PROTOCOL.md 3)");
static_assert(ALTCTRL_MAX_PACKET > ALTCTRL_HEADER_SIZE, "packet cap must leave room for a payload");

// ---------------------------------------------------------------------------
// 12-byte header writer/parser, little-endian, per-field memcpy.
// Deliberately NOT a packed struct: per-field memcpy is portable and readable,
// and there is no alignment/padding surprise to reason about.
// Defined inline here on purpose: header-only, no extra .cpp.
// ---------------------------------------------------------------------------
inline size_t altctrlWriteHeader(uint8_t* buf, uint8_t msgType, uint32_t seq,
                                 uint16_t sessionId, uint8_t flags) {
  buf[0] = 0x41;                             // 'A'
  buf[1] = 0x43;                             // 'C'
  buf[2] = ALTCTRL_PROTOCOL_VERSION;
  buf[3] = msgType;
  memcpy(buf + 4, &seq, 4);                  // ESP32 is little-endian; no byte swap
  memcpy(buf + 8, &sessionId, 2);
  buf[10] = flags;
  buf[11] = 0;                               // reserved, must be 0
  return ALTCTRL_HEADER_SIZE;
}

// Returns false on: len < 12, bad magic, or version mismatch.
// Any out-pointer may be null.
inline bool altctrlParseHeader(const uint8_t* buf, size_t len, uint8_t* outType,
                               uint32_t* outSeq, uint16_t* outSession, uint8_t* outFlags) {
  if (len < ALTCTRL_HEADER_SIZE) return false;
  if (buf[0] != 0x41 || buf[1] != 0x43) return false;
  if (buf[2] != ALTCTRL_PROTOCOL_VERSION) return false;
  if (outType)    *outType = buf[3];
  if (outSeq)     memcpy(outSeq, buf + 4, 4);
  if (outSession) memcpy(outSession, buf + 8, 2);
  if (outFlags)   *outFlags = buf[10];
  return true;
}
