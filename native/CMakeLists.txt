cmake_minimum_required(VERSION 3.24)
project(ChikaiSharpNative VERSION 1.10.1 LANGUAGES C CXX)
if(NOT WIN32)
  message(FATAL_ERROR "The WPF frontend targets Windows.")
endif()

list(APPEND CMAKE_MODULE_PATH "${CMAKE_CURRENT_SOURCE_DIR}/cmake")
set(CHIAKI_LIB_ENABLE_OPUS ON)
set(CHIAKI_ENABLE_FFMPEG_DECODER ON)
set(CHIAKI_USE_SYSTEM_CURL ON)
set(BUILD_SHARED_LIBS OFF)
find_package(Python3 REQUIRED COMPONENTS Interpreter)
set(PYTHON_EXECUTABLE "${Python3_EXECUTABLE}")
include(cmake/StreamDependencies.cmake)
get_filename_component(ffmpeg_root "${CMAKE_CURRENT_SOURCE_DIR}/../toolchain/ffmpeg" ABSOLUTE)
foreach(component IN ITEMS avcodec avutil swscale)
  set(import_lib "${ffmpeg_root}/lib/lib${component}.dll.a")
  if(NOT EXISTS "${import_lib}")
    message(FATAL_ERROR "Missing slim FFmpeg import library: ${import_lib}. See README.md.")
  endif()
  add_library(FFMPEG::${component} UNKNOWN IMPORTED GLOBAL)
  set_target_properties(FFMPEG::${component} PROPERTIES
    IMPORTED_LOCATION "${import_lib}"
    INTERFACE_INCLUDE_DIRECTORIES "${ffmpeg_root}/include")
endforeach()
add_subdirectory(third-party)
add_subdirectory(core)

find_package(PkgConfig REQUIRED)
pkg_check_modules(Media REQUIRED IMPORTED_TARGET sdl2)
add_library(chikai SHARED
  bridge/bridge.c
  bridge/stream.c
  bridge/speech.c
  bridge/psn.c
  bridge/hdr.c
)
target_link_libraries(chikai PRIVATE chiaki-lib FFMPEG::swscale PkgConfig::Media Stream::speexdsp Stream::placebo)
set_target_properties(chikai PROPERTIES PREFIX "")
install(TARGETS chikai RUNTIME DESTINATION . COMPONENT Wpf)
find_file(SDL3_RUNTIME SDL3.dll HINTS "$ENV{CHIAKI_TOOLCHAIN_BIN}" REQUIRED)
# FFmpeg's optional Vulkan decoder loads the loader by name.
find_file(VULKAN_RUNTIME vulkan-1.dll HINTS "$ENV{CHIAKI_TOOLCHAIN_BIN}" REQUIRED)
install(FILES "${SDL3_RUNTIME}" "${VULKAN_RUNTIME}" DESTINATION . COMPONENT Wpf)
install(CODE "set(ffmpeg_bin \"${ffmpeg_root}/bin\")" COMPONENT Wpf)
install(CODE [[
  if(POLICY CMP0207)
    cmake_policy(SET CMP0207 NEW)
  endif()
  file(GET_RUNTIME_DEPENDENCIES
    LIBRARIES "$<TARGET_FILE:chikai>" "$ENV{CHIAKI_TOOLCHAIN_BIN}/SDL3.dll"
    DIRECTORIES "${ffmpeg_bin}" "$ENV{CHIAKI_TOOLCHAIN_BIN}"
    POST_EXCLUDE_REGEXES "[Ww][Ii][Nn][Dd][Oo][Ww][Ss][/\\\\](System32|SYSTEM32|system32|SysWOW64)"
    PRE_EXCLUDE_REGEXES "^api-ms-" "^ext-ms-"
    RESOLVED_DEPENDENCIES_VAR dependencies)
  foreach(dependency IN LISTS dependencies)
    get_filename_component(name "${dependency}" NAME)
    if(EXISTS "${ffmpeg_bin}/${name}" AND NOT dependency STREQUAL "${ffmpeg_bin}/${name}")
      message(FATAL_ERROR "Unexpected FFmpeg runtime: ${dependency}")
    endif()
    file(INSTALL "${dependency}" DESTINATION "${CMAKE_INSTALL_PREFIX}")
  endforeach()
]] COMPONENT Wpf)
