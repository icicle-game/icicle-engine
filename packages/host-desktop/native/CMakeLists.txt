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
  GIT_TAG 3.4
  GIT_SHALLOW TRUE
)
FetchContent_MakeAvailable(glfw)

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

if(NOT DEFINED NODE_INCLUDE_DIR OR "${NODE_INCLUDE_DIR}" STREQUAL "")
  execute_process(
    COMMAND node -p "require('path').resolve(process.execPath, '../../include/node')"
    OUTPUT_VARIABLE NODE_INCLUDE_DIR
    OUTPUT_STRIP_TRAILING_WHITESPACE
    RESULT_VARIABLE NODE_INC_RES
  )
  if(NOT NODE_INC_RES EQUAL 0)
    message(FATAL_ERROR "Failed to locate Node.js N-API headers; pass -DNODE_INCLUDE_DIR=<path>.")
  endif()
endif()

set(ICICLE_DESKTOP_SOURCES
  src/addon.cpp
  src/window_glfw.cpp
  src/vulkan_probe.cpp
  src/vulkan_compute_upscaler.cpp
  src/upscaler_registry.cpp
  src/upscaler_xess.cpp
  src/upscaler_dlss.cpp
  src/upscaler_fsr.cpp
  src/upscaler_directsr.cpp
)

if(APPLE)
  list(APPEND ICICLE_DESKTOP_SOURCES src/upscaler_metalfx.mm)
  set_source_files_properties(src/upscaler_metalfx.mm PROPERTIES COMPILE_OPTIONS "-fobjc-arc")
endif()

add_library(icicle_desktop SHARED ${ICICLE_DESKTOP_SOURCES})

target_include_directories(icicle_desktop PRIVATE
  "${NODE_INCLUDE_DIR}"
  "${CMAKE_CURRENT_SOURCE_DIR}/src"
)

target_compile_definitions(icicle_desktop PRIVATE
  NAPI_VERSION=9
  VK_NO_PROTOTYPES
)

set_target_properties(icicle_desktop PROPERTIES
  OUTPUT_NAME "icicle-desktop"
  PREFIX ""
  SUFFIX ".node"
  POSITION_INDEPENDENT_CODE ON
)

if(MSVC)
  target_compile_options(icicle_desktop PRIVATE /W4 /EHsc)
else()
  target_compile_options(icicle_desktop PRIVATE -Wall -Wextra -Wpedantic)
endif()

target_link_libraries(icicle_desktop PRIVATE glfw)

if(UNIX AND NOT APPLE)
  find_package(X11 REQUIRED)
  target_link_libraries(icicle_desktop PRIVATE dl ${X11_LIBRARIES})
elseif(APPLE)
  target_link_options(icicle_desktop PRIVATE "-undefined" "dynamic_lookup")
  target_link_libraries(icicle_desktop PRIVATE
    "-framework Metal"
    "-framework MetalFX"
    "-framework Foundation"
  )
elseif(WIN32)
  target_compile_definitions(icicle_desktop PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN)
  if(MINGW)
    target_link_options(icicle_desktop PRIVATE -static -static-libgcc -static-libstdc++)
  endif()
  target_link_libraries(icicle_desktop PRIVATE d3d12 dxgi)
  if(NOT DEFINED NODE_LIB_PATH OR "${NODE_LIB_PATH}" STREQUAL "")
    message(FATAL_ERROR "NODE_LIB_PATH must be set on Windows to link against node.lib.")
  endif()
  target_link_libraries(icicle_desktop PRIVATE "${NODE_LIB_PATH}")
endif()
