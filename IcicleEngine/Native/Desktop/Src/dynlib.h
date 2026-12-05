#pragma once

#include "sha256.h"

#include <cstring>
#include <filesystem>
#include <string>

#ifdef _WIN32
#include <windows.h>
#else
#include <cerrno>
#include <dlfcn.h>
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace icicle::desktop {

#ifdef _WIN32
using DynLibHandle = HMODULE;
#else
using DynLibHandle = void*;
#endif

inline DynLibHandle openDynLibSystem(const char* name) {
  if (!name || name[0] == '\0') return nullptr;
#ifdef _WIN32
  return LoadLibraryExA(name, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
#else
  return dlopen(name, RTLD_NOW | RTLD_LOCAL);
#endif
}

inline DynLibHandle openDynLib(const char* path) {
  if (!path || path[0] == '\0') return nullptr;
#ifdef _WIN32
  const bool isDriveAbs =
      ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) &&
      path[1] == ':' && (path[2] == '\\' || path[2] == '/');
  const bool isUncAbs =
      (path[0] == '\\' && path[1] == '\\') || (path[0] == '/' && path[1] == '/');
  const DWORD flags = (isDriveAbs || isUncAbs)
      ? (LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32 |
         LOAD_LIBRARY_SEARCH_APPLICATION_DIR)
      : (LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_APPLICATION_DIR);
  return LoadLibraryExA(path, nullptr, flags);
#else
  return dlopen(path, RTLD_NOW | RTLD_LOCAL);
#endif
}

inline bool verifyTrustedSharedLibrary(
    const char* label,
    const char* shaEnvName,
    const std::string& rawPath,
    const std::string& expectedSha256,
    std::string& canonicalOut,
    std::string& computedShaOut,
    std::string& reasonOut) {
  const std::string lbl = label ? label : "native";
  const std::string env = shaEnvName ? shaEnvName : "SHA256";
  if (rawPath.empty()) {
    reasonOut = "Empty " + lbl + " library path";
    return false;
  }
  if (expectedSha256.size() != 64) {
    reasonOut = "Refused untrusted external " + lbl + " library (" + rawPath +
                "): explicit 64-hex SHA-256 pin (" + env + ") is required";
    return false;
  }

  std::error_code ec;
  std::filesystem::path p(rawPath);
  if (!p.is_absolute()) {
    reasonOut = "Refused untrusted external " + lbl + " library (" + rawPath +
                "): absolute canonical path required";
    return false;
  }
  std::filesystem::path canonical = std::filesystem::canonical(p, ec);
  if (ec || !std::filesystem::is_regular_file(canonical, ec)) {
    reasonOut = "External " + lbl + " library not found or not a regular file: " + rawPath;
    return false;
  }

  std::string actualHex;
#if !defined(_WIN32)
  const int fd = ::open(canonical.c_str(), O_RDONLY | O_CLOEXEC | O_NOFOLLOW);
  if (fd < 0) {
    reasonOut = "Unable to open external " + lbl + " library: " + canonical.string();
    return false;
  }
  struct stat st {};
  if (::fstat(fd, &st) != 0 || !S_ISREG(st.st_mode)) {
    ::close(fd);
    reasonOut = "Unable to stat external " + lbl + " library: " + canonical.string();
    return false;
  }
  if ((st.st_mode & 0022) != 0) {
    ::close(fd);
    reasonOut = "Refused untrusted external " + lbl + " library (" + canonical.string() +
                "): file must not be group/world-writable";
    return false;
  }
  Sha256 hasher;
  uint8_t chunk[16384];
  for (;;) {
    const ssize_t n = ::read(fd, chunk, sizeof(chunk));
    if (n > 0) {
      hasher.update(chunk, static_cast<size_t>(n));
    } else if (n == 0) {
      break;
    } else if (errno != EINTR) {
      ::close(fd);
      reasonOut = "I/O error while reading file for SHA-256 verification: " + canonical.string();
      return false;
    }
  }
  ::close(fd);
  actualHex = Sha256::toHex(hasher.finalize());
#else
  if (!sha256FileHex(canonical.string(), actualHex, reasonOut)) {
    return false;
  }
#endif

  if (!constantTimeHexEquals(actualHex, expectedSha256)) {
    reasonOut = "Refused untrusted external " + lbl + " library (" + canonical.string() +
                "): SHA-256 mismatch (got " + actualHex + ")";
    return false;
  }

  canonicalOut = canonical.string();
  computedShaOut = actualHex;
  return true;
}

template <typename Fn>
inline Fn loadDynSym(DynLibHandle handle, const char* symbol) {
  if (!handle) return nullptr;
#ifdef _WIN32
  return reinterpret_cast<Fn>(GetProcAddress(handle, symbol));
#else
  return reinterpret_cast<Fn>(dlsym(handle, symbol));
#endif
}

inline void closeDynLib(DynLibHandle handle) {
  if (!handle) return;
#ifdef _WIN32
  FreeLibrary(handle);
#else
  dlclose(handle);
#endif
}

inline std::string lastDynLibError() {
#ifdef _WIN32
  DWORD code = GetLastError();
  return "Win32 error " + std::to_string(code);
#else
  const char* err = dlerror();
  return err ? std::string(err) : std::string("unknown dlopen error");
#endif
}

}  // namespace icicle::desktop
