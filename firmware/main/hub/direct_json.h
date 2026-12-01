// Reading a cloud service's JSON answer, and a value deep inside it, found by a dotted path the hub sends
// ("results.channels.0.alternatives.0.transcript").
// Header-only so the desktop tests can use it with ArduinoJson.
#pragma once

#include <ArduinoJson.h>

#include <stdint.h>
#include <stdlib.h>
#include <string>

namespace hub {
namespace direct {

// How deep an answer may nest. ArduinoJson stops at 10 unless told otherwise, and Deepgram's answer goes to 11
// (results > channels > alternatives > paragraphs > paragraphs > sentences), so every Deepgram answer was
// "something I couldn't read". Each level costs the task some stack, so it isn't unlimited.
constexpr uint8_t kAnswerDepth = 16;

// Parses a whole answer. False when it isn't JSON (or nests deeper than kAnswerDepth, or there's no memory).
inline bool readAnswer(JsonDocument& d, const std::string& body) {
  return !deserializeJson(d, body, DeserializationOption::NestingLimit(kAnswerDepth));
}

// Each part is a property name, or a number that indexes an array. A plain name ("text") is the top-level property.
// Null (unset) when anything on the way is missing.
inline JsonVariantConst jsonAt(JsonVariantConst v, const std::string& path) {
  size_t start = 0;
  for (;;) {
    size_t dot = path.find('.', start);
    std::string part = path.substr(start, dot == std::string::npos ? std::string::npos : dot - start);
    bool index = !part.empty() && part.find_first_not_of("0123456789") == std::string::npos;
    if (index && v.is<JsonArrayConst>())
      v = v[(size_t)strtoul(part.c_str(), nullptr, 10)];
    else if (v.is<JsonObjectConst>())
      v = v[part];
    else
      return JsonVariantConst();
    if (v.isNull() || dot == std::string::npos) return v;
    start = dot + 1;
  }
}

}  // namespace direct
}  // namespace hub
