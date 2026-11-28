#pragma once

#include <string>

#ifdef _WIN32
#include <windows.h>
#else
#include <dlfcn.h>
#endif

namespace icicle::desktop {

#ifdef _WIN32
using DynLibHandle = HMODULE;
#else
using DynLibHandle = void*;
#endif

inline DynLibHandle openDynLib(const char* name) {
#ifdef _WIN32
  return LoadLibraryA(name);
#else
  return dlopen(name, RTLD_NOW | RTLD_LOCAL);
#endif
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
