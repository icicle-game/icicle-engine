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
if(ANDROID)
  if(ANDROID_ABI STREQUAL "x86_64")
    set(WGPU_RUST_TARGET x86_64-linux-android)
  elseif(ANDROID_ABI STREQUAL "arm64-v8a")
    set(WGPU_RUST_TARGET aarch64-linux-android)
  else()
    message(FATAL_ERROR "Unsupported Android ABI: ${ANDROID_ABI}")
  endif()
  get_filename_component(NDK_BIN "${CMAKE_C_COMPILER}" DIRECTORY)
  string(REPLACE "-" "_" RUST_ENV "${WGPU_RUST_TARGET}")
  string(TOUPPER "${RUST_ENV}" RUST_ENV)
  set(NDK_LINKER "${NDK_BIN}/${WGPU_RUST_TARGET}${ANDROID_PLATFORM_LEVEL}-clang")
  if(NOT EXISTS "${NDK_LINKER}")
    message(FATAL_ERROR "Missing Android linker ${NDK_LINKER}")
  endif()
  set(WGPU_CARGO_EXTRA_ENV
    "CARGO_TARGET_${RUST_ENV}_LINKER=${NDK_LINKER}"
    "CARGO_TARGET_${RUST_ENV}_RUSTFLAGS=-C link-arg=-Wl,-z,max-page-size=16384"
    "BINDGEN_EXTRA_CLANG_ARGS=--sysroot=${CMAKE_SYSROOT} --target=${WGPU_RUST_TARGET}${ANDROID_PLATFORM_LEVEL}")
  set(WGPU_CARGO_TARGET --target ${WGPU_RUST_TARGET} --no-default-features --features vulkan,wgsl)
  set(WGPU_TARGET_LIB "${WGPU_TARGET_DIR}/${WGPU_RUST_TARGET}/release/libwgpu_native.so")
elseif(CMAKE_SYSTEM_NAME STREQUAL "iOS")
  if(CMAKE_OSX_SYSROOT MATCHES "[Ss]imulator")
    set(WGPU_RUST_TARGET aarch64-apple-ios-sim)
  else()
    set(WGPU_RUST_TARGET aarch64-apple-ios)
  endif()
  set(WGPU_CARGO_TARGET --target ${WGPU_RUST_TARGET} --no-default-features --features metal,wgsl)
  set(WGPU_TARGET_LIB "${WGPU_TARGET_DIR}/${WGPU_RUST_TARGET}/release/libwgpu_native.a")
elseif(WIN32)
  if(NOT DEFINED WGPU_RUST_TARGET OR "${WGPU_RUST_TARGET}" STREQUAL "")
    if(MSVC)
      set(WGPU_RUST_TARGET x86_64-pc-windows-msvc)
    elseif(MINGW AND CMAKE_C_COMPILER_ID STREQUAL "Clang")
      set(WGPU_RUST_TARGET x86_64-pc-windows-gnullvm)
    else()
      set(WGPU_RUST_TARGET x86_64-pc-windows-gnu)
    endif()
  endif()
  set(WGPU_TARGET_LIB "${WGPU_TARGET_DIR}/${WGPU_RUST_TARGET}/release/wgpu_native.dll")
  set(WGPU_CARGO_TARGET --target ${WGPU_RUST_TARGET})
  if(WGPU_RUST_TARGET STREQUAL "x86_64-pc-windows-gnullvm")
    set(WGPU_CARGO_EXTRA_ENV
      "BINDGEN_EXTRA_CLANG_ARGS=--target=x86_64-w64-windows-gnu"
      "CARGO_TARGET_X86_64_PC_WINDOWS_GNULLVM_RUSTFLAGS=-C target-feature=+crt-static")
  endif()
elseif(APPLE)
  set(WGPU_TARGET_LIB "${WGPU_TARGET_DIR}/release/libwgpu_native.dylib")
else()
  set(WGPU_TARGET_LIB "${WGPU_TARGET_DIR}/release/libwgpu_native.so")
endif()

if(DEFINED ENV{RUSTUP_TOOLCHAIN})
  set(WGPU_RUSTUP_TOOLCHAIN "$ENV{RUSTUP_TOOLCHAIN}")
else()
  set(WGPU_RUSTUP_TOOLCHAIN stable)
endif()

add_custom_target(wgpu_native ALL
  COMMAND ${CMAKE_COMMAND} -E env "RUSTUP_TOOLCHAIN=${WGPU_RUSTUP_TOOLCHAIN}" "CARGO_TARGET_DIR=${WGPU_TARGET_DIR}" ${WGPU_CARGO_EXTRA_ENV}
    "${CARGO}" build --release --locked ${WGPU_CARGO_TARGET}
  COMMAND ${CMAKE_COMMAND} -E copy_if_different "${WGPU_TARGET_LIB}" "${CMAKE_CURRENT_BINARY_DIR}/"
  WORKING_DIRECTORY "${wgpu_native_SOURCE_DIR}"
  BYPRODUCTS "${WGPU_TARGET_LIB}"
  USES_TERMINAL)
