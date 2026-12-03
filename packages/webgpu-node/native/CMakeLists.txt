cmake_minimum_required(VERSION 3.20)
project(icicle_webgpu_node LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

# wgpu-native from source at a fixed tag, with wgpu-native.patch applied: the patch turns paths that
# abort the process into WebGPU errors. Set FETCHCONTENT_SOURCE_DIR_WGPU_NATIVE to an already
# patched checkout to build without fetching.
include(FetchContent)
set(WGPU_NATIVE_PATCH "${CMAKE_CURRENT_SOURCE_DIR}/wgpu-native.patch")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${WGPU_NATIVE_PATCH}")
file(SHA256 "${WGPU_NATIVE_PATCH}" WGPU_NATIVE_PATCH_HASH)
FetchContent_Declare(wgpu_native
  GIT_REPOSITORY https://github.com/gfx-rs/wgpu-native.git
  GIT_TAG v29.0.1.1
  GIT_SHALLOW TRUE
  GIT_SUBMODULES ffi/webgpu-headers
  UPDATE_DISCONNECTED TRUE
  # The hash in the command reapplies an edited patch to a clean tree.
  PATCH_COMMAND git checkout -q -- src
    COMMAND git apply "${WGPU_NATIVE_PATCH}"
    COMMAND ${CMAKE_COMMAND} -E echo "applied wgpu-native.patch ${WGPU_NATIVE_PATCH_HASH}"
  # Sources only: wgpu-native is built with cargo below.
  SOURCE_SUBDIR cmake-none)
FetchContent_MakeAvailable(wgpu_native)

find_program(CARGO cargo REQUIRED)
set(WGPU_TARGET_DIR "${CMAKE_CURRENT_BINARY_DIR}/wgpu-target")
if(WIN32)
  if(NOT DEFINED WGPU_RUST_TARGET OR "${WGPU_RUST_TARGET}" STREQUAL "")
    if(MSVC)
      set(WGPU_RUST_TARGET x86_64-pc-windows-msvc)
    elseif(MINGW AND CMAKE_CXX_COMPILER_ID STREQUAL "Clang")
      set(WGPU_RUST_TARGET x86_64-pc-windows-gnullvm)
    else()
      set(WGPU_RUST_TARGET x86_64-pc-windows-gnu)
    endif()
  endif()
  set(WGPU_RELEASE_DIR "${WGPU_TARGET_DIR}/${WGPU_RUST_TARGET}/release")
  if(MSVC)
    set(WGPU_NATIVE_LIB "${WGPU_RELEASE_DIR}/wgpu_native.dll.lib")
  else()
    set(WGPU_NATIVE_LIB "${WGPU_RELEASE_DIR}/libwgpu_native.dll.a")
  endif()
  set(WGPU_NATIVE_DLL "${WGPU_RELEASE_DIR}/wgpu_native.dll")
  set(WGPU_CARGO_TARGET --target ${WGPU_RUST_TARGET})
  if(WGPU_RUST_TARGET STREQUAL "x86_64-pc-windows-gnullvm")
    set(WGPU_CARGO_EXTRA_ENV
      "BINDGEN_EXTRA_CLANG_ARGS=--target=x86_64-w64-windows-gnu"
      "CARGO_TARGET_X86_64_PC_WINDOWS_GNULLVM_RUSTFLAGS=-C target-feature=+crt-static")
  endif()
else()
  set(WGPU_RELEASE_DIR "${WGPU_TARGET_DIR}/release")
  set(WGPU_NATIVE_LIB "${WGPU_RELEASE_DIR}/libwgpu_native.so")
endif()
# The tag pins an older toolchain in rust-toolchain.toml; any recent stable builds it.
if(DEFINED ENV{RUSTUP_TOOLCHAIN})
  set(WGPU_RUSTUP_TOOLCHAIN "$ENV{RUSTUP_TOOLCHAIN}")
else()
  set(WGPU_RUSTUP_TOOLCHAIN stable)
endif()
# Always run: cargo itself knows when nothing changed.
add_custom_target(wgpu_native_build
  COMMAND ${CMAKE_COMMAND} -E env "RUSTUP_TOOLCHAIN=${WGPU_RUSTUP_TOOLCHAIN}" "CARGO_TARGET_DIR=${WGPU_TARGET_DIR}" ${WGPU_CARGO_EXTRA_ENV}
    "${CARGO}" build --release --locked ${WGPU_CARGO_TARGET}
  WORKING_DIRECTORY "${wgpu_native_SOURCE_DIR}"
  BYPRODUCTS "${WGPU_NATIVE_LIB}"
  USES_TERMINAL)

if(NOT DEFINED NODE_INCLUDE_DIR OR "${NODE_INCLUDE_DIR}" STREQUAL "")
  execute_process(
    COMMAND node -p "require('path').resolve(process.execPath, '../../include/node')"
    OUTPUT_VARIABLE NODE_INCLUDE_DIR
    OUTPUT_STRIP_TRAILING_WHITESPACE
    RESULT_VARIABLE NODE_INC_RES)
  if(NOT NODE_INC_RES EQUAL 0)
    message(FATAL_ERROR "Failed to locate Node.js N-API headers; pass -DNODE_INCLUDE_DIR=<path>.")
  endif()
endif()

file(GLOB WEBGPU_NODE_SOURCES CONFIGURE_DEPENDS
  src/dawn/node/*.cpp
  src/dawn/node/binding/*.cpp
  src/dawn/node/interop/*.cpp
  gen/src/dawn/node/interop/WebGPU.cpp)

# The C++ header includes <webgpu/webgpu.h>, the layout of wgpu-native's release zips.
configure_file("${wgpu_native_SOURCE_DIR}/ffi/webgpu-headers/webgpu.h" wgpu-include/webgpu/webgpu.h COPYONLY)
configure_file("${wgpu_native_SOURCE_DIR}/ffi/wgpu.h" wgpu-include/webgpu/wgpu.h COPYONLY)

add_library(icicle_webgpu SHARED ${WEBGPU_NODE_SOURCES})

target_include_directories(icicle_webgpu PRIVATE
  "${CMAKE_CURRENT_SOURCE_DIR}"
  "${CMAKE_CURRENT_SOURCE_DIR}/gen"
  "${CMAKE_CURRENT_SOURCE_DIR}/include")
target_include_directories(icicle_webgpu SYSTEM PRIVATE
  "${NODE_INCLUDE_DIR}"
  "${CMAKE_CURRENT_BINARY_DIR}/wgpu-include")

target_compile_definitions(icicle_webgpu PRIVATE NAPI_VERSION=9)

set_target_properties(icicle_webgpu PROPERTIES
  OUTPUT_NAME "icicle-webgpu"
  PREFIX ""
  SUFFIX ".node")

add_dependencies(icicle_webgpu wgpu_native_build)
target_link_libraries(icicle_webgpu PRIVATE "${WGPU_NATIVE_LIB}")

if(UNIX AND NOT APPLE)
  # Find libwgpu_native.so next to the addon.
  set_target_properties(icicle_webgpu PROPERTIES
    BUILD_RPATH "$ORIGIN"
    INSTALL_RPATH "$ORIGIN"
    BUILD_WITH_INSTALL_RPATH ON)
  add_custom_command(TARGET icicle_webgpu POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${WGPU_NATIVE_LIB}" "$<TARGET_FILE_DIR:icicle_webgpu>/")
elseif(WIN32)
  target_compile_definitions(icicle_webgpu PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN)
  if(MINGW)
    target_link_options(icicle_webgpu PRIVATE -static -static-libgcc -static-libstdc++)
  endif()
  if(NOT DEFINED NODE_LIB_PATH OR "${NODE_LIB_PATH}" STREQUAL "")
    message(FATAL_ERROR "NODE_LIB_PATH must be set on Windows to link against node.lib.")
  endif()
  target_link_libraries(icicle_webgpu PRIVATE "${NODE_LIB_PATH}")
  add_custom_command(TARGET icicle_webgpu POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${WGPU_NATIVE_DLL}" "$<TARGET_FILE_DIR:icicle_webgpu>/")
endif()
