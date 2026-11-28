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

set(FT_DISABLE_ZLIB ON CACHE BOOL "" FORCE)
set(FT_DISABLE_BZIP2 ON CACHE BOOL "" FORCE)
set(FT_DISABLE_PNG ON CACHE BOOL "" FORCE)
set(FT_DISABLE_HARFBUZZ ON CACHE BOOL "" FORCE)
set(FT_DISABLE_BROTLI ON CACHE BOOL "" FORCE)
set(SKIP_INSTALL_ALL ON CACHE BOOL "" FORCE)

FetchContent_Declare(
  freetype
  GIT_REPOSITORY https://github.com/freetype/freetype.git
  GIT_TAG VER-2-13-3
  GIT_SHALLOW TRUE
)
FetchContent_MakeAvailable(freetype)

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
  src/font_rasterizer.cpp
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

target_link_libraries(icicle_desktop PRIVATE glfw freetype)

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
  target_link_libraries(icicle_desktop PRIVATE d3d12 dxgi)
  if(DEFINED NODE_LIB_PATH AND NOT "${NODE_LIB_PATH}" STREQUAL "")
    target_link_libraries(icicle_desktop PRIVATE "${NODE_LIB_PATH}")
  endif()
endif()
