cmake_minimum_required(VERSION 3.20)
project(icicle_webgpu_node LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

# WGPU_NATIVE_DIR: a wgpu-native checkout built with `cargo build --release` (headers in ffi/,
# library in target/<triple>/release or target/release).
if(NOT DEFINED WGPU_NATIVE_DIR)
  message(FATAL_ERROR "Pass -DWGPU_NATIVE_DIR=<wgpu-native checkout>.")
endif()
if(NOT DEFINED WGPU_NATIVE_LIB)
  if(WIN32)
    # The GNU build (x86_64-pc-windows-gnu): import library, with the DLL beside it.
    set(WGPU_NATIVE_LIB "${WGPU_NATIVE_DIR}/target/x86_64-pc-windows-gnu/release/libwgpu_native.dll.a")
    set(WGPU_NATIVE_DLL "${WGPU_NATIVE_DIR}/target/x86_64-pc-windows-gnu/release/wgpu_native.dll")
  else()
    set(WGPU_NATIVE_LIB "${WGPU_NATIVE_DIR}/target/release/libwgpu_native.so")
  endif()
endif()

if(NOT DEFINED NODE_INCLUDE_DIR OR "${NODE_INCLUDE_DIR}" STREQUAL "")
  execute_process(
    COMMAND node -p "require('path').resolve(process.execPath, '../../include/node')"
    OUTPUT_VARIABLE NODE_INCLUDE_DIR
    OUTPUT_STRIP_TRAILING_WHITESPACE)
endif()

file(GLOB WEBGPU_NODE_SOURCES
  src/dawn/node/*.cpp
  src/dawn/node/binding/*.cpp
  src/dawn/node/interop/*.cpp
  gen/src/dawn/node/interop/WebGPU.cpp
  src/icicle/*.cpp)

# The C++ header includes <webgpu/webgpu.h>, the layout of wgpu-native's release zips.
configure_file("${WGPU_NATIVE_DIR}/ffi/webgpu-headers/webgpu.h" wgpu-include/webgpu/webgpu.h COPYONLY)
configure_file("${WGPU_NATIVE_DIR}/ffi/wgpu.h" wgpu-include/webgpu/wgpu.h COPYONLY)

add_library(icicle_webgpu SHARED ${WEBGPU_NODE_SOURCES})

target_include_directories(icicle_webgpu PRIVATE
  "${CMAKE_CURRENT_SOURCE_DIR}"
  "${CMAKE_CURRENT_SOURCE_DIR}/gen"
  "${CMAKE_CURRENT_SOURCE_DIR}/include")
target_include_directories(icicle_webgpu SYSTEM PRIVATE
  "${NODE_INCLUDE_DIR}"
  "${CMAKE_CURRENT_BINARY_DIR}/wgpu-include")

target_compile_definitions(icicle_webgpu PRIVATE NAPI_VERSION=9 NAPI_DISABLE_CPP_EXCEPTIONS)

set_target_properties(icicle_webgpu PROPERTIES
  OUTPUT_NAME "icicle-webgpu"
  PREFIX ""
  SUFFIX ".node")

target_link_libraries(icicle_webgpu PRIVATE "${WGPU_NATIVE_LIB}")

if(UNIX AND NOT APPLE)
  # Find libwgpu_native.so next to the addon.
  set_target_properties(icicle_webgpu PROPERTIES BUILD_RPATH "$ORIGIN" INSTALL_RPATH "$ORIGIN")
  add_custom_command(TARGET icicle_webgpu POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${WGPU_NATIVE_LIB}" "$<TARGET_FILE_DIR:icicle_webgpu>/")
elseif(WIN32)
  target_compile_definitions(icicle_webgpu PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN)
  if(DEFINED NODE_LIB_PATH)
    target_link_libraries(icicle_webgpu PRIVATE "${NODE_LIB_PATH}")
  endif()
  add_custom_command(TARGET icicle_webgpu POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${WGPU_NATIVE_DLL}" "$<TARGET_FILE_DIR:icicle_webgpu>/")
endif()
