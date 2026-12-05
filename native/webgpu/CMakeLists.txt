cmake_minimum_required(VERSION 3.20)
project(wgpu_native_dist LANGUAGES C)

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
    elseif(MINGW AND CMAKE_C_COMPILER_ID STREQUAL "Clang")
      set(WGPU_RUST_TARGET x86_64-pc-windows-gnullvm)
    else()
      set(WGPU_RUST_TARGET x86_64-pc-windows-gnu)
    endif()
  endif()
  set(WGPU_NATIVE_SHARED "${WGPU_TARGET_DIR}/${WGPU_RUST_TARGET}/release/wgpu_native.dll")
  set(WGPU_CARGO_TARGET --target ${WGPU_RUST_TARGET})
  if(WGPU_RUST_TARGET STREQUAL "x86_64-pc-windows-gnullvm")
    set(WGPU_CARGO_EXTRA_ENV
      "BINDGEN_EXTRA_CLANG_ARGS=--target=x86_64-w64-windows-gnu"
      "CARGO_TARGET_X86_64_PC_WINDOWS_GNULLVM_RUSTFLAGS=-C target-feature=+crt-static")
  endif()
elseif(APPLE)
  set(WGPU_NATIVE_SHARED "${WGPU_TARGET_DIR}/release/libwgpu_native.dylib")
else()
  set(WGPU_NATIVE_SHARED "${WGPU_TARGET_DIR}/release/libwgpu_native.so")
endif()

if(DEFINED ENV{RUSTUP_TOOLCHAIN})
  set(WGPU_RUSTUP_TOOLCHAIN "$ENV{RUSTUP_TOOLCHAIN}")
else()
  set(WGPU_RUSTUP_TOOLCHAIN stable)
endif()

add_custom_target(wgpu_native ALL
  COMMAND ${CMAKE_COMMAND} -E env "RUSTUP_TOOLCHAIN=${WGPU_RUSTUP_TOOLCHAIN}" "CARGO_TARGET_DIR=${WGPU_TARGET_DIR}" ${WGPU_CARGO_EXTRA_ENV}
    "${CARGO}" build --release --locked ${WGPU_CARGO_TARGET}
  COMMAND ${CMAKE_COMMAND} -E copy_if_different "${WGPU_NATIVE_SHARED}" "${CMAKE_CURRENT_BINARY_DIR}/"
  WORKING_DIRECTORY "${wgpu_native_SOURCE_DIR}"
  BYPRODUCTS "${WGPU_NATIVE_SHARED}"
  USES_TERMINAL)
