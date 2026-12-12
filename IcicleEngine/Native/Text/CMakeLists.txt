cmake_minimum_required(VERSION 3.20)
project(icicle_text LANGUAGES C CXX)

set(CMAKE_C_STANDARD 11)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

set(FT_TAG "VER-2-15-0")
set(FT_COMMIT "37515cf56ba3349656049edbed89ffc6f6466f2d")
set(HB_TAG "15.1.0")
set(HB_COMMIT "3df40d9b98d6b32f0e4288d4ecfbb158ddb3a372")

set(CACHE_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../../.icicle/scratch/build-wasm")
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

set(ICICLE_LIBRARY_TYPE SHARED)
if(CMAKE_SYSTEM_NAME STREQUAL "iOS")
  set(ICICLE_LIBRARY_TYPE STATIC)
endif()
add_library(icicle_text ${ICICLE_LIBRARY_TYPE}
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
  target_link_libraries(icicle_text PRIVATE m)
endif()
