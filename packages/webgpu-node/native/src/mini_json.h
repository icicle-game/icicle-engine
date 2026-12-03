#pragma once

#include <cmath>
#include <cstdint>
#include <cstring>
#include <cstdio>
#include <cstdlib>
#include <iomanip>
#include <map>
#include <sstream>
#include <string>
#include <vector>

namespace icicle::wgpu_ffi {

struct Json {
  enum class Type { Null, Bool, Number, String, Array, Object };
  Type type = Type::Null;
  bool b = false;
  double num = 0.0;
  std::string str;
  std::vector<Json> arr;
  std::map<std::string, Json> obj;

  bool isNull() const { return type == Type::Null; }
  bool isObject() const { return type == Type::Object; }
  bool isArray() const { return type == Type::Array; }
  bool isString() const { return type == Type::String; }
  bool isNumber() const { return type == Type::Number; }
  bool isBool() const { return type == Type::Bool; }

  const Json* get(const std::string& k) const {
    if (type != Type::Object) return nullptr;
    auto it = obj.find(k);
    return it == obj.end() ? nullptr : &it->second;
  }

  std::string getStr(const std::string& k, const std::string& def = "") const {
    auto* v = get(k);
    return (v && v->isString()) ? v->str : def;
  }
  bool getBool(const std::string& k, bool def = false) const {
    auto* v = get(k);
    return (v && v->isBool()) ? v->b : def;
  }
  double getNum(const std::string& k, double def = 0.0) const {
    auto* v = get(k);
    return (v && v->isNumber()) ? v->num : def;
  }
  uint32_t getU32(const std::string& k, uint32_t def = 0) const {
    auto* v = get(k);
    return (v && v->isNumber()) ? static_cast<uint32_t>(v->num) : def;
  }
  int32_t getI32(const std::string& k, int32_t def = 0) const {
    auto* v = get(k);
    return (v && v->isNumber()) ? static_cast<int32_t>(v->num) : def;
  }
  uint64_t getU64(const std::string& k, uint64_t def = 0) const {
    auto* v = get(k);
    if (!v) return def;
    if (v->isString()) {
      if (v->str.empty()) return def;
      return static_cast<uint64_t>(std::strtoull(v->str.c_str(), nullptr, 0));
    }
    if (v->isNumber()) return static_cast<uint64_t>(v->num);
    return def;
  }
};

class JsonParser {
 public:
  explicit JsonParser(const char* s) : p_(s ? s : "") {}

  bool parse(Json& out) {
    skipWs();
    if (!parseValue(out)) return false;
    skipWs();
    return *p_ == '\0';
  }

 private:
  const char* p_;

  void skipWs() {
    while (*p_ == ' ' || *p_ == '\t' || *p_ == '\n' || *p_ == '\r') ++p_;
  }

  bool parseValue(Json& out) {
    skipWs();
    char c = *p_;
    if (c == 'n') {
      if (std::strncmp(p_, "null", 4) != 0) return false;
      p_ += 4;
      out.type = Json::Type::Null;
      return true;
    }
    if (c == 't') {
      if (std::strncmp(p_, "true", 4) != 0) return false;
      p_ += 4;
      out.type = Json::Type::Bool;
      out.b = true;
      return true;
    }
    if (c == 'f') {
      if (std::strncmp(p_, "false", 5) != 0) return false;
      p_ += 5;
      out.type = Json::Type::Bool;
      out.b = false;
      return true;
    }
    if (c == '"') {
      out.type = Json::Type::String;
      return parseString(out.str);
    }
    if (c == '[') {
      out.type = Json::Type::Array;
      ++p_;
      skipWs();
      if (*p_ == ']') { ++p_; return true; }
      while (true) {
        Json elem;
        if (!parseValue(elem)) return false;
        out.arr.push_back(std::move(elem));
        skipWs();
        if (*p_ == ',') { ++p_; continue; }
        if (*p_ == ']') { ++p_; return true; }
        return false;
      }
    }
    if (c == '{') {
      out.type = Json::Type::Object;
      ++p_;
      skipWs();
      if (*p_ == '}') { ++p_; return true; }
      while (true) {
        skipWs();
        std::string key;
        if (*p_ != '"' || !parseString(key)) return false;
        skipWs();
        if (*p_ != ':') return false;
        ++p_;
        Json val;
        if (!parseValue(val)) return false;
        out.obj.emplace(std::move(key), std::move(val));
        skipWs();
        if (*p_ == ',') { ++p_; continue; }
        if (*p_ == '}') { ++p_; return true; }
        return false;
      }
    }
    if (c == '-' || (c >= '0' && c <= '9')) {
      char* end = nullptr;
      double v = std::strtod(p_, &end);
      if (end == p_) return false;
      p_ = end;
      out.type = Json::Type::Number;
      out.num = v;
      return true;
    }
    return false;
  }

  bool parseString(std::string& out) {
    if (*p_ != '"') return false;
    ++p_;
    out.clear();
    while (*p_ != '\0') {
      char c = *p_++;
      if (c == '"') return true;
      if (c == '\\') {
        char e = *p_++;
        switch (e) {
          case '"': out.push_back('"'); break;
          case '\\': out.push_back('\\'); break;
          case '/': out.push_back('/'); break;
          case 'b': out.push_back('\b'); break;
          case 'f': out.push_back('\f'); break;
          case 'n': out.push_back('\n'); break;
          case 'r': out.push_back('\r'); break;
          case 't': out.push_back('\t'); break;
          case 'u': {
            unsigned code = 0;
            for (int i = 0; i < 4; ++i) {
              char h = *p_++;
              code <<= 4;
              if (h >= '0' && h <= '9') code |= static_cast<unsigned>(h - '0');
              else if (h >= 'a' && h <= 'f') code |= static_cast<unsigned>(h - 'a' + 10);
              else if (h >= 'A' && h <= 'F') code |= static_cast<unsigned>(h - 'A' + 10);
              else return false;
            }
            if (code < 0x80) {
              out.push_back(static_cast<char>(code));
            } else if (code < 0x800) {
              out.push_back(static_cast<char>(0xC0 | (code >> 6)));
              out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
            } else {
              out.push_back(static_cast<char>(0xE0 | (code >> 12)));
              out.push_back(static_cast<char>(0x80 | ((code >> 6) & 0x3F)));
              out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
            }
            break;
          }
          default: return false;
        }
      } else {
        out.push_back(c);
      }
    }
    return false;
  }
};

inline bool parseJson(const char* s, Json& out) {
  return JsonParser(s).parse(out);
}

inline std::string jsonEscape(const std::string& s) {
  std::string out;
  out.reserve(s.size() + 2);
  out.push_back('"');
  for (unsigned char c : s) {
    switch (c) {
      case '"': out += "\\\""; break;
      case '\\': out += "\\\\"; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (c < 0x20) {
          char buf[8];
          std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned>(c));
          out += buf;
        } else {
          out.push_back(static_cast<char>(c));
        }
        break;
    }
  }
  out.push_back('"');
  return out;
}

inline std::string fmtHex(uint64_t v) {
  if (v == 0) return "";
  char buf[32];
  std::snprintf(buf, sizeof(buf), "0x%llx", static_cast<unsigned long long>(v));
  return std::string(buf);
}

}  // namespace icicle::wgpu_ffi
