# Select real archives explicitly: MinGW also supplies lib<name>.dll.a import libraries.
find_package(PkgConfig REQUIRED)
foreach(name IN ITEMS opus speexdsp json-c miniupnpc event placebo)
  find_file(archive_${name} NAMES lib${name}.a HINTS "$ENV{CHIAKI_TOOLCHAIN_BIN}/../lib" REQUIRED)
  add_library(Stream::${name} STATIC IMPORTED GLOBAL)
  set_target_properties(Stream::${name} PROPERTIES IMPORTED_LOCATION "${archive_${name}}")
endforeach()
set_property(TARGET Stream::miniupnpc PROPERTY INTERFACE_COMPILE_DEFINITIONS MINIUPNP_STATICLIB)
set_property(TARGET Stream::event PROPERTY INTERFACE_LINK_LIBRARIES "ws2_32;shell32;advapi32;bcrypt;iphlpapi")

# Keep the D3D11 shader compiler, HLSL translation and color-management paths.
include(FetchContent)
function(add_d3d11_spirv_cross)
  # The upstream project declares its options with a CMake 3.10 policy baseline.
  set(CMAKE_POLICY_DEFAULT_CMP0077 NEW)
  set(SPIRV_CROSS_STATIC ON)
  set(SPIRV_CROSS_SHARED OFF)
  set(SPIRV_CROSS_ENABLE_C_API ON)
  set(SPIRV_CROSS_ENABLE_GLSL ON)
  set(SPIRV_CROSS_ENABLE_HLSL ON)
  set(SPIRV_CROSS_ENABLE_MSL OFF)
  set(SPIRV_CROSS_ENABLE_CPP OFF)
  set(SPIRV_CROSS_ENABLE_REFLECT OFF)
  set(SPIRV_CROSS_ENABLE_UTIL OFF)
  set(SPIRV_CROSS_CLI OFF)
  set(SPIRV_CROSS_ENABLE_TESTS OFF)
  set(SPIRV_CROSS_SKIP_INSTALL ON)
  FetchContent_Declare(stream_spirv_cross
    URL "${CMAKE_CURRENT_LIST_DIR}/../third-party/spirv-cross-1.4.363.0.tar.gz"
    URL_HASH SHA256=f708982e88b763ef5b0394ed468fc2c3628f68cdab89f2e7a946cd628c04e721
  )
  FetchContent_MakeAvailable(stream_spirv_cross)
endfunction()
add_d3d11_spirv_cross()

pkg_check_modules(PlaceboDeps REQUIRED IMPORTED_TARGET shaderc lcms2 dovi vulkan)
set_target_properties(Stream::placebo PROPERTIES
  INTERFACE_COMPILE_DEFINITIONS PL_STATIC
  INTERFACE_LINK_LIBRARIES "spirv-cross-c;PkgConfig::PlaceboDeps;stdc++;shlwapi;version"
)

# Keep HTTP(S) and WebSocket support, including the Windows native root store.
function(add_stream_curl)
  set(BUILD_STATIC_LIBS ON)
  set(BUILD_SHARED_LIBS OFF)
  set(BUILD_CURL_EXE OFF)
  set(BUILD_TESTING OFF)
  set(BUILD_EXAMPLES OFF)
  set(BUILD_LIBCURL_DOCS OFF)
  set(BUILD_MISC_DOCS OFF)
  set(CURL_DISABLE_INSTALL ON)
  set(CURL_USE_OPENSSL ON)
  set(CURL_USE_LIBSSH2 OFF)
  set(CURL_USE_LIBSSH OFF)
  set(USE_NGTCP2 OFF)
  set(USE_QUICHE OFF)
  FetchContent_Declare(stream_curl
    URL "${CMAKE_CURRENT_LIST_DIR}/../third-party/curl-8.24.0.tar.xz"
    URL_HASH SHA256=fc2186817a3966cc99567da5d7284bcd5ed0538d654a634f666ebeeeebe4b174
  )
  FetchContent_MakeAvailable(stream_curl)
endfunction()
add_stream_curl()
