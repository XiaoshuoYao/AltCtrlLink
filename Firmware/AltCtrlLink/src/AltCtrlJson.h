#pragma once
//
// AltCtrlJson.h — a deliberately tiny FLAT-OBJECT JSON value extractor.
//
// Why this exists instead of a JSON library:
// across the whole of protocol v1 the DEVICE only ever needs to read two string
// fields out of one message (CLAIM's `role` and `claimer`, PROTOCOL.md §6.2).
// SCHEMA (§6.6) is *generated* here with snprintf and INPUT/OUTPUT (§7) are binary,
// so a general recursive parser would never be exercised. PROTOCOL.md §6.0 also
// guarantees every control payload is a flat object — no nesting, no arrays
// (except SCHEMA, which the device never parses), no dictionaries, no null.
// A dependency-free ~150-line scanner keeps "copy the folder and it compiles" true
// and adds zero dynamic allocation.
//
// This is a real SCANNER, not strstr(): strstr(json, "\"role\"") would happily match
// that text inside a *value* (a claimer literally named `"role"`), so keys are only
// ever compared at key positions.
//
// Everything operates on (ptr, len). The received payload is NOT NUL-terminated —
// never call strlen() on it.
//
#include <Arduino.h>
#include <string.h>
#include <limits.h>

// Returned by the internal scanners to mean "malformed / out of bounds".
#define ALTCTRL_JSON_BAD ((size_t)-1)

inline size_t altctrlJsonSkipWs(const char* s, size_t len, size_t i) {
  while (i < len && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) {
    ++i;
  }
  return i;
}

// s[i] must be '"'. Reports the RAW span between the quotes (escapes NOT resolved)
// and returns the index just past the closing quote, or ALTCTRL_JSON_BAD.
inline size_t altctrlJsonScanString(const char* s, size_t len, size_t i,
                                    size_t* outStart, size_t* outLen) {
  if (i >= len || s[i] != '"') return ALTCTRL_JSON_BAD;
  ++i;
  const size_t start = i;
  while (i < len) {
    const char c = s[i];
    if (c == '\\') {
      if (i + 1 >= len) return ALTCTRL_JSON_BAD;   // dangling escape at the very end
      i += 2;                                      // skip the escaped char, whatever it is
      continue;
    }
    if (c == '"') {
      if (outStart != NULL) *outStart = start;
      if (outLen != NULL)   *outLen   = i - start;
      return i + 1;
    }
    ++i;
  }
  return ALTCTRL_JSON_BAD;                          // unterminated string
}

// A non-string value: number, true, false, null. Runs to the next ',' / '}' / whitespace.
// '{' and '[' are rejected on purpose — §6.0 forbids nesting in anything the device parses,
// and refusing is strictly safer than guessing where a nested value ends.
inline size_t altctrlJsonScanScalar(const char* s, size_t len, size_t i,
                                    size_t* outStart, size_t* outLen) {
  const size_t start = i;
  while (i < len) {
    const char c = s[i];
    if (c == ',' || c == '}' || c == ' ' || c == '\t' || c == '\n' || c == '\r') break;
    if (c == '{' || c == '[' || c == '"' || c == ']') return ALTCTRL_JSON_BAD;
    ++i;
  }
  if (i == start) return ALTCTRL_JSON_BAD;          // empty value, e.g. {"a":,}
  if (outStart != NULL) *outStart = start;
  if (outLen != NULL)   *outLen   = i - start;
  return i;
}

// Walks the top-level object once, comparing `key` only at key positions.
// On success reports the value's raw span and whether it was a quoted string.
//
// Key escapes are deliberately NOT unescaped before comparing: every key in protocol v1
// is a plain ASCII identifier, so a key that contains an escape simply never matches.
// Every loop iteration consumes at least one key string plus ':' plus one value byte, so
// the scan always makes progress and can never spin.
inline bool altctrlJsonFind(const char* json, size_t len, const char* key,
                            size_t* outValueStart, size_t* outValueLen, bool* outIsString) {
  if (json == NULL || key == NULL || len == 0) return false;

  const size_t keyLen = strlen(key);
  if (keyLen == 0) return false;

  size_t i = altctrlJsonSkipWs(json, len, 0);
  if (i >= len || json[i] != '{') return false;
  i = altctrlJsonSkipWs(json, len, i + 1);
  if (i < len && json[i] == '}') return false;      // empty object

  while (i < len) {
    size_t kStart = 0, kLen = 0;
    size_t next = altctrlJsonScanString(json, len, i, &kStart, &kLen);
    if (next == ALTCTRL_JSON_BAD) return false;

    i = altctrlJsonSkipWs(json, len, next);
    if (i >= len || json[i] != ':') return false;
    i = altctrlJsonSkipWs(json, len, i + 1);
    if (i >= len) return false;

    const bool match = (kLen == keyLen) && (memcmp(json + kStart, key, keyLen) == 0);

    size_t vStart = 0, vLen = 0;
    bool isString;
    if (json[i] == '"') {
      isString = true;
      next = altctrlJsonScanString(json, len, i, &vStart, &vLen);
    } else {
      isString = false;
      next = altctrlJsonScanScalar(json, len, i, &vStart, &vLen);
    }
    if (next == ALTCTRL_JSON_BAD) return false;

    if (match) {
      if (outValueStart != NULL) *outValueStart = vStart;
      if (outValueLen   != NULL) *outValueLen   = vLen;
      if (outIsString   != NULL) *outIsString   = isString;
      return true;
    }

    i = altctrlJsonSkipWs(json, len, next);
    if (i >= len) return false;
    if (json[i] == ',') {
      i = altctrlJsonSkipWs(json, len, i + 1);
      continue;
    }
    return false;                                   // '}' (key absent) or malformed
  }
  return false;
}

// Copies the string value of `key` into dst, resolving JSON escapes.
// dst is ALWAYS NUL-terminated and never overflows; an over-long value is truncated.
// Returns false when the key is absent, the payload is malformed, or the value is not a string.
//
// \uXXXX is not produced anywhere in protocol v1; if one ever arrives the escape is copied
// through as plain characters rather than half-decoded. Callers that embed the result in
// outgoing JSON must scrub it anyway — see altctrlSanitizeLabel() in AltCtrlDevice.cpp.
inline bool altctrlJsonGetString(const char* json, size_t len, const char* key,
                                 char* dst, size_t dstSize) {
  if (dst == NULL || dstSize == 0) return false;
  dst[0] = '\0';

  size_t vStart = 0, vLen = 0;
  bool isString = false;
  if (!altctrlJsonFind(json, len, key, &vStart, &vLen, &isString)) return false;
  if (!isString) return false;

  const size_t cap = dstSize - 1;
  size_t o = 0;
  for (size_t k = 0; k < vLen && o < cap; ++k) {
    char c = json[vStart + k];
    if (c == '\\' && (k + 1) < vLen) {
      const char e = json[vStart + k + 1];
      ++k;
      switch (e) {
        case '"':  c = '"';  break;
        case '\\': c = '\\'; break;
        case '/':  c = '/';  break;
        case 'n':  c = '\n'; break;
        case 't':  c = '\t'; break;
        case 'r':  c = '\r'; break;
        case 'b':  c = '\b'; break;
        case 'f':  c = '\f'; break;
        default:   c = e;    break;
      }
    }
    dst[o++] = c;
  }
  dst[o] = '\0';
  return true;
}

// Same scanner, integer values ("t", "protocol", "seqAck", ...).
// Returns false when the key is absent, the value is not a bare integer, or it overflows long.
//
// No call site in M2 on purpose; kept for M3/M4. (`protocol` is already gated by the header
// version byte, PROTOCOL.md §3.2 step 3, and HEARTBEAT's `t`/`seqAck` are diagnostics the
// device does not act on.) It is `inline` and unreferenced, so it costs no flash.
inline bool altctrlJsonGetInt(const char* json, size_t len, const char* key, long* out) {
  size_t vStart = 0, vLen = 0;
  bool isString = false;
  if (!altctrlJsonFind(json, len, key, &vStart, &vLen, &isString)) return false;
  if (isString) return false;

  size_t k = 0;
  bool negative = false;
  if (k < vLen && (json[vStart + k] == '-' || json[vStart + k] == '+')) {
    negative = (json[vStart + k] == '-');
    ++k;
  }
  if (k >= vLen) return false;

  long value = 0;
  for (; k < vLen; ++k) {
    const char c = json[vStart + k];
    if (c < '0' || c > '9') return false;           // floats / true / false / null
    const long digit = (long)(c - '0');
    if (value > (LONG_MAX - digit) / 10) return false;
    value = value * 10 + digit;
  }

  if (out != NULL) *out = negative ? -value : value;
  return true;
}
