cmake_minimum_required(VERSION 3.20)
project(icicle_webgpu_ffi LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

include(FetchContent)
set(WGPU_NATIVE_PATCH "${CMAKE_CURRENT_SOURCE_DIR}/wgpu-native.patch")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${WGPU_NATIVE_PATCH}")
file(SHA256 "${WGPU_NATIVE_PATCH}" WGPU_NATIVE_PATCH_HASH)
FetchContent_Declare(wgpu_native
  GIT_REPOSITORY https://github.com/gfx-rs/wgpu-native.git
  # v29.0.1.1
  GIT_TAG 6aed50955d934ac36049ba8d002034841633ae02
  GIT_SUBMODULES ffi/webgpu-headers
  UPDATE_DISCONNECTED TRUE
  PATCH_COMMAND git checkout -q -- src
    COMMAND git apply "${WGPU_NATIVE_PATCH}"
    COMMAND ${CMAKE_COMMAND} -E echo "applied wgpu-native.patch ${WGPU_NATIVE_PATCH_HASH}"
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

if(DEFINED ENV{RUSTUP_TOOLCHAIN})
  set(WGPU_RUSTUP_TOOLCHAIN "$ENV{RUSTUP_TOOLCHAIN}")
else()
  set(WGPU_RUSTUP_TOOLCHAIN stable)
endif()

add_custom_target(wgpu_native_build
  COMMAND ${CMAKE_COMMAND} -E env "RUSTUP_TOOLCHAIN=${WGPU_RUSTUP_TOOLCHAIN}" "CARGO_TARGET_DIR=${WGPU_TARGET_DIR}" ${WGPU_CARGO_EXTRA_ENV}
    "${CARGO}" build --release --locked ${WGPU_CARGO_TARGET}
  WORKING_DIRECTORY "${wgpu_native_SOURCE_DIR}"
  BYPRODUCTS "${WGPU_NATIVE_LIB}"
  USES_TERMINAL)

configure_file("${wgpu_native_SOURCE_DIR}/ffi/webgpu-headers/webgpu.h" wgpu-include/webgpu/webgpu.h COPYONLY)
configure_file("${wgpu_native_SOURCE_DIR}/ffi/wgpu.h" wgpu-include/webgpu/wgpu.h COPYONLY)

add_library(icicle_webgpu SHARED src/ffi_api.cpp)

target_include_directories(icicle_webgpu PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/src")
target_include_directories(icicle_webgpu SYSTEM PRIVATE "${CMAKE_CURRENT_BINARY_DIR}/wgpu-include")

set_target_properties(icicle_webgpu PROPERTIES
  OUTPUT_NAME "icicle_webgpu"
  POSITION_INDEPENDENT_CODE ON)
if(WIN32)
  set_target_properties(icicle_webgpu PROPERTIES PREFIX "")
endif()

add_dependencies(icicle_webgpu wgpu_native_build)
target_link_libraries(icicle_webgpu PRIVATE "${WGPU_NATIVE_LIB}")

if(UNIX AND NOT APPLE)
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
  add_custom_command(TARGET icicle_webgpu POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${WGPU_NATIVE_DLL}" "$<TARGET_FILE_DIR:icicle_webgpu>/")
endif()
