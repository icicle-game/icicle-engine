cmake_minimum_required(VERSION 3.20)
project(icicle_jolt LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
set(CMAKE_CXX_VISIBILITY_PRESET hidden)
set(CMAKE_VISIBILITY_INLINES_HIDDEN ON)

set(JOLT_TAG "v5.7.0")
set(JOLT_COMMIT "cf16769bb0ede9c45d57d06068ff0689e9702f5c")
set(JOLT_URL "https://github.com/jrouwe/JoltPhysics.git")

function(resolve_jolt_cache out_var)
  if(DEFINED ENV{ICICLE_JOLT_SRC_CACHE} AND NOT "$ENV{ICICLE_JOLT_SRC_CACHE}" STREQUAL "")
    set(${out_var} "$ENV{ICICLE_JOLT_SRC_CACHE}" PARENT_SCOPE)
    return()
  endif()
  set(local_cache "${CMAKE_CURRENT_SOURCE_DIR}/../../.icicle/scratch/build-wasm")
  if(EXISTS "${local_cache}/jolt/.git")
    set(${out_var} "${local_cache}" PARENT_SCOPE)
    return()
  endif()
  execute_process(
    COMMAND git -C "${CMAKE_CURRENT_SOURCE_DIR}" rev-parse --git-common-dir
    OUTPUT_VARIABLE common_git
    OUTPUT_STRIP_TRAILING_WHITESPACE
    RESULT_VARIABLE rc
    ERROR_QUIET
  )
  if(rc EQUAL 0 AND NOT "${common_git}" STREQUAL "")
    get_filename_component(common_abs "${common_git}" ABSOLUTE BASE_DIR "${CMAKE_CURRENT_SOURCE_DIR}")
    get_filename_component(repo_root "${common_abs}" DIRECTORY)
    set(shared_cache "${repo_root}/IcicleEngine/.icicle/scratch/build-wasm")
    if(EXISTS "${shared_cache}/jolt/.git")
      set(${out_var} "${shared_cache}" PARENT_SCOPE)
      return()
    endif()
  endif()
  set(${out_var} "${local_cache}" PARENT_SCOPE)
endfunction()

resolve_jolt_cache(CACHE_ROOT)
set(JOLT_DIR "${CACHE_ROOT}/jolt")

if(NOT EXISTS "${JOLT_DIR}/.git")
  file(MAKE_DIRECTORY "${CACHE_ROOT}")
  execute_process(
    COMMAND git clone -q --depth 1 --branch "${JOLT_TAG}" "${JOLT_URL}" "${JOLT_DIR}"
    RESULT_VARIABLE rc
  )
  if(NOT rc EQUAL 0)
    message(FATAL_ERROR "Failed to clone ${JOLT_URL} at ${JOLT_TAG}")
  endif()
endif()

execute_process(
  COMMAND git -C "${JOLT_DIR}" rev-parse HEAD
  OUTPUT_VARIABLE actual_commit
  OUTPUT_STRIP_TRAILING_WHITESPACE
  RESULT_VARIABLE rc2
)
if(NOT rc2 EQUAL 0 OR NOT "${actual_commit}" STREQUAL "${JOLT_COMMIT}")
  message(FATAL_ERROR "${JOLT_DIR} is at '${actual_commit}', expected pinned commit '${JOLT_COMMIT}'")
endif()
execute_process(
  COMMAND git -C "${JOLT_DIR}" status --porcelain
  OUTPUT_VARIABLE dirty_status
  OUTPUT_STRIP_TRAILING_WHITESPACE
  RESULT_VARIABLE rc3
)
if(NOT rc3 EQUAL 0 OR NOT "${dirty_status}" STREQUAL "")
  message(FATAL_ERROR "${JOLT_DIR} has a dirty working tree; clean or remove the cached repository")
endif()

set(CROSS_PLATFORM_DETERMINISTIC ON CACHE BOOL "" FORCE)
set(CPP_EXCEPTIONS_ENABLED OFF CACHE BOOL "" FORCE)
set(CPP_RTTI_ENABLED OFF CACHE BOOL "" FORCE)
set(INTERPROCEDURAL_OPTIMIZATION OFF CACHE BOOL "" FORCE)
set(GENERATE_DEBUG_SYMBOLS OFF CACHE BOOL "" FORCE)
set(FLOATING_POINT_EXCEPTIONS_ENABLED OFF CACHE BOOL "" FORCE)
set(ENABLE_ALL_WARNINGS OFF CACHE BOOL "" FORCE)
set(OBJECT_LAYER_BITS 16 CACHE STRING "" FORCE)
set(USE_AVX OFF CACHE BOOL "" FORCE)
set(USE_AVX2 OFF CACHE BOOL "" FORCE)
set(USE_AVX512 OFF CACHE BOOL "" FORCE)
set(USE_FMADD OFF CACHE BOOL "" FORCE)
set(USE_F16C OFF CACHE BOOL "" FORCE)
set(USE_LZCNT OFF CACHE BOOL "" FORCE)
set(USE_TZCNT OFF CACHE BOOL "" FORCE)
set(DEBUG_RENDERER_IN_DEBUG_AND_RELEASE OFF CACHE BOOL "" FORCE)
set(PROFILER_IN_DEBUG_AND_RELEASE OFF CACHE BOOL "" FORCE)
set(ENABLE_OBJECT_STREAM OFF CACHE BOOL "" FORCE)
set(ENABLE_INSTALL OFF CACHE BOOL "" FORCE)
set(JPH_USE_DX12 OFF CACHE BOOL "" FORCE)
set(JPH_USE_VK OFF CACHE BOOL "" FORCE)
set(JPH_USE_MTL OFF CACHE BOOL "" FORCE)
set(JPH_USE_CPU_COMPUTE OFF CACHE BOOL "" FORCE)
set(TARGET_UNIT_TESTS OFF CACHE BOOL "" FORCE)
set(TARGET_HELLO_WORLD OFF CACHE BOOL "" FORCE)
set(TARGET_SAMPLES OFF CACHE BOOL "" FORCE)
set(TARGET_PERFORMANCE_TEST OFF CACHE BOOL "" FORCE)

add_subdirectory("${JOLT_DIR}/Build" "${CMAKE_CURRENT_BINARY_DIR}/jolt" EXCLUDE_FROM_ALL)

add_library(icicle_jolt SHARED
  "${CMAKE_CURRENT_SOURCE_DIR}/IcicleJolt.cpp"
)

target_link_libraries(icicle_jolt PRIVATE Jolt)
target_compile_definitions(icicle_jolt PRIVATE NDEBUG)

if(NOT MSVC)
  target_compile_options(icicle_jolt PRIVATE -O2 -ffp-contract=off -fvisibility=hidden -fno-exceptions -fno-rtti)
endif()

if(MINGW)
  target_link_options(icicle_jolt PRIVATE -static -static-libgcc -static-libstdc++)
elseif(UNIX AND NOT APPLE)
  target_compile_options(icicle_jolt PRIVATE -fstack-protector-strong)
  target_link_libraries(icicle_jolt PRIVATE m)
  target_link_options(icicle_jolt PRIVATE -Wl,-z,relro,-z,now -Wl,-z,noexecstack -Wl,--exclude-libs,ALL -Wl,--gc-sections)
endif()
