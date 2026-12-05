cmake_minimum_required(VERSION 3.20)
project(icicle_text LANGUAGES C CXX)

set(CMAKE_C_STANDARD 11)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

set(FT_TAG "VER-2-15-0")
set(FT_COMMIT "37515cf56ba3349656049edbed89ffc6f6466f2d")
set(HB_TAG "15.1.0")
set(HB_COMMIT "3df40d9b98d6b32f0e4288d4ecfbb158ddb3a372")

function(resolve_text_cache out_var)
  if(DEFINED ENV{ICICLE_TEXT_SRC_CACHE} AND NOT "$ENV{ICICLE_TEXT_SRC_CACHE}" STREQUAL "")
    set(${out_var} "$ENV{ICICLE_TEXT_SRC_CACHE}" PARENT_SCOPE)
    return()
  endif()
  set(local_cache "${CMAKE_CURRENT_SOURCE_DIR}/../../.icicle/scratch/build-wasm")
  if(EXISTS "${local_cache}/freetype/.git" AND EXISTS "${local_cache}/harfbuzz/.git")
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
    if(EXISTS "${shared_cache}/freetype/.git" AND EXISTS "${shared_cache}/harfbuzz/.git")
      set(${out_var} "${shared_cache}" PARENT_SCOPE)
      return()
    endif()
  endif()
  set(${out_var} "${local_cache}" PARENT_SCOPE)
endfunction()

resolve_text_cache(CACHE_ROOT)
set(FT_DIR "${CACHE_ROOT}/freetype")
set(HB_DIR "${CACHE_ROOT}/harfbuzz")

function(ensure_pinned_repo dir url tag expected_commit)
  if(NOT EXISTS "${dir}/.git")
    file(MAKE_DIRECTORY "${CACHE_ROOT}")
    execute_process(
      COMMAND git clone -q --depth 1 --branch "${tag}" "${url}" "${dir}"
      RESULT_VARIABLE rc
    )
    if(NOT rc EQUAL 0)
      message(FATAL_ERROR "Failed to clone ${url} at ${tag}")
    endif()
  endif()
  execute_process(
    COMMAND git -C "${dir}" rev-parse HEAD
    OUTPUT_VARIABLE actual_commit
    OUTPUT_STRIP_TRAILING_WHITESPACE
    RESULT_VARIABLE rc2
  )
  if(NOT rc2 EQUAL 0 OR NOT "${actual_commit}" STREQUAL "${expected_commit}")
    message(FATAL_ERROR "${dir} is at '${actual_commit}', expected pinned commit '${expected_commit}'")
  endif()
  execute_process(
    COMMAND git -C "${dir}" status --porcelain
    OUTPUT_VARIABLE dirty_status
    OUTPUT_STRIP_TRAILING_WHITESPACE
    RESULT_VARIABLE rc3
  )
  if(NOT rc3 EQUAL 0 OR NOT "${dirty_status}" STREQUAL "")
    message(FATAL_ERROR "${dir} has a dirty working tree; clean or remove the cached repository")
  endif()
endfunction()

ensure_pinned_repo("${FT_DIR}" "https://gitlab.freedesktop.org/freetype/freetype.git" "${FT_TAG}" "${FT_COMMIT}")
ensure_pinned_repo("${HB_DIR}" "https://github.com/harfbuzz/harfbuzz.git" "${HB_TAG}" "${HB_COMMIT}")

set(FT_SOURCES
  "${FT_DIR}/src/base/ftsystem.c"
  "${FT_DIR}/src/base/ftinit.c"
  "${FT_DIR}/src/base/ftdebug.c"
  "${FT_DIR}/src/base/ftbase.c"
  "${FT_DIR}/src/base/ftmm.c"
  "${FT_DIR}/src/truetype/truetype.c"
  "${FT_DIR}/src/sfnt/sfnt.c"
  "${FT_DIR}/src/cff/cff.c"
  "${FT_DIR}/src/psaux/psaux.c"
  "${FT_DIR}/src/pshinter/pshinter.c"
  "${FT_DIR}/src/psnames/psnames.c"
  "${FT_DIR}/src/autofit/autofit.c"
  "${FT_DIR}/src/smooth/smooth.c"
)

add_library(icicle_text SHARED
  ${FT_SOURCES}
  "${HB_DIR}/src/harfbuzz.cc"
  "${CMAKE_CURRENT_SOURCE_DIR}/IcicleText.c"
)

target_compile_definitions(icicle_text PRIVATE
  FT2_BUILD_LIBRARY
  "FT_CONFIG_OPTIONS_H=<icicle_ftoption.h>"
  "FT_CONFIG_MODULES_H=<icicle_ftmodule.h>"
  HB_NO_MT
  NDEBUG
)

target_include_directories(icicle_text PRIVATE
  "${CMAKE_CURRENT_SOURCE_DIR}/Config"
  "${FT_DIR}/include"
  "${HB_DIR}/src"
)

if(NOT MSVC)
  target_compile_options(icicle_text PRIVATE -O2 -fvisibility=hidden)
  target_compile_options(icicle_text PRIVATE $<$<COMPILE_LANGUAGE:CXX>:-fno-exceptions -fno-rtti>)
endif()

if(MINGW)
  target_link_options(icicle_text PRIVATE -static -static-libgcc -static-libstdc++)
elseif(UNIX AND NOT APPLE)
  target_compile_options(icicle_text PRIVATE -fstack-protector-strong)
  target_link_options(icicle_text PRIVATE -Wl,-z,relro,-z,now -Wl,-z,noexecstack -Wl,--exclude-libs,ALL)
  target_link_libraries(icicle_text PRIVATE m)
endif()
