cmake_minimum_required(VERSION 3.20)
project(icicle_host_desktop LANGUAGES C CXX)

if(APPLE)
  enable_language(OBJCXX)
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

include(FetchContent)

set(GLFW_BUILD_DOCS OFF CACHE BOOL "" FORCE)
set(GLFW_BUILD_TESTS OFF CACHE BOOL "" FORCE)
set(GLFW_BUILD_EXAMPLES OFF CACHE BOOL "" FORCE)
set(GLFW_INSTALL OFF CACHE BOOL "" FORCE)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
if(UNIX AND NOT APPLE)
  set(GLFW_BUILD_X11 ON CACHE BOOL "" FORCE)
  set(GLFW_BUILD_WAYLAND OFF CACHE BOOL "" FORCE)
endif()

FetchContent_Declare(
  glfw
  GIT_REPOSITORY https://github.com/glfw/glfw.git
  # v3.4
  GIT_TAG 7b6aead9fb88b3623e3b3725ebb42670cbe4c579
)
FetchContent_MakeAvailable(glfw)

FetchContent_Declare(
  miniaudio
  GIT_REPOSITORY https://github.com/mackron/miniaudio.git
  # v0.11.26 (includes WAV BEXT metadata bounds fix)
  GIT_TAG 877ea4a7c2601c7b0f2a44e83dfac42e6470fea6
)
FetchContent_Populate(miniaudio)

# GLFW 3.4 on X11 reports a key press even when the input method consumed it (XFilterEvent
# returned True), so Enter or Backspace pressed while composing would also reach the App. Report
# only unfiltered presses; an input method that does not consume a key forwards it back unfiltered.
set(_glfw_x11_window "${glfw_SOURCE_DIR}/src/x11_window.c")
file(READ "${_glfw_x11_window}" _glfw_x11_src)
if(NOT _glfw_x11_src MATCHES "icicle: drop XIM-filtered key presses")
  set(_glfw_x11_patched "${_glfw_x11_src}")
  string(REPLACE
    "if (diff == event->xkey.time || (diff > 0 && diff < ((Time)1 << 31)))"
    "if (!filtered && (diff == event->xkey.time || (diff > 0 && diff < ((Time)1 << 31))))"
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(REPLACE
    "XLookupString(&event->xkey, NULL, 0, &keysym, NULL);"
    "XLookupString(&event->xkey, NULL, 0, &keysym, NULL);\n                if (filtered) // icicle: drop XIM-filtered key presses\n                    return;"
    _glfw_x11_patched "${_glfw_x11_patched}")
  string(FIND "${_glfw_x11_patched}" "!filtered && (diff" _glfw_patch_a)
  string(FIND "${_glfw_x11_patched}" "icicle: drop XIM-filtered key presses" _glfw_patch_b)
  if(_glfw_patch_a EQUAL -1 OR _glfw_patch_b EQUAL -1)
    message(FATAL_ERROR "GLFW x11_window.c no longer matches the XIM key filter patch.")
  endif()
  file(WRITE "${_glfw_x11_window}" "${_glfw_x11_patched}")
endif()

set(ICICLE_DESKTOP_SOURCES
  Src/ffi_api.cpp
  Src/audio_miniaudio.cpp
  Src/window_glfw.cpp
  Src/vulkan_probe.cpp
  Src/vulkan_compute_upscaler.cpp
  Src/upscaler_registry.cpp
  Src/upscaler_xess.cpp
  Src/upscaler_dlss.cpp
  Src/upscaler_fsr.cpp
  Src/upscaler_directsr.cpp
)

if(APPLE)
  list(APPEND ICICLE_DESKTOP_SOURCES Src/upscaler_metalfx.mm)
  set_source_files_properties(Src/upscaler_metalfx.mm PROPERTIES COMPILE_OPTIONS "-fobjc-arc")
endif()

add_library(icicle_desktop SHARED ${ICICLE_DESKTOP_SOURCES})

target_include_directories(icicle_desktop PRIVATE
  "${CMAKE_CURRENT_SOURCE_DIR}/Src"
  "${miniaudio_SOURCE_DIR}"
)

target_compile_definitions(icicle_desktop PRIVATE
  VK_NO_PROTOTYPES
)

set_target_properties(icicle_desktop PROPERTIES
  OUTPUT_NAME "icicle_desktop"
  POSITION_INDEPENDENT_CODE ON
)
if(WIN32)
  set_target_properties(icicle_desktop PROPERTIES PREFIX "")
endif()

if(MSVC)
  target_compile_options(icicle_desktop PRIVATE /W4 /EHsc)
else()
  target_compile_options(icicle_desktop PRIVATE -Wall -Wextra -Wpedantic)
  set_source_files_properties(Src/audio_miniaudio.cpp PROPERTIES COMPILE_OPTIONS "-Wno-unused-function;-Wno-pedantic;-Wno-missing-field-initializers")
endif()

target_link_libraries(icicle_desktop PRIVATE glfw)

if(UNIX AND NOT APPLE)
  find_package(X11 REQUIRED)
  find_package(Threads REQUIRED)
  target_compile_options(icicle_desktop PRIVATE
    -fstack-protector-strong
    -fvisibility=hidden
    -fvisibility-inlines-hidden
  )
  target_link_options(icicle_desktop PRIVATE
    -Wl,-z,relro,-z,now
    -Wl,-z,noexecstack
    -Wl,--exclude-libs,ALL
  )
  target_link_libraries(icicle_desktop PRIVATE dl m Threads::Threads ${X11_LIBRARIES})
elseif(APPLE)
  target_link_libraries(icicle_desktop PRIVATE
    "-framework Metal"
    "-framework MetalFX"
    "-framework Foundation"
    "-framework CoreAudio"
    "-framework AudioToolbox"
  )
elseif(WIN32)
  target_compile_definitions(icicle_desktop PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN)
  if(MINGW)
    target_link_options(icicle_desktop PRIVATE -static -static-libgcc -static-libstdc++)
  endif()
  target_link_libraries(icicle_desktop PRIVATE d3d12 dxgi ole32)
endif()
