cmake_minimum_required (VERSION 3.13.4)
cmake_policy(SET CMP0015 NEW)

if(POLICY CMP0135)
    cmake_policy(SET CMP0135 NEW)
endif()

# macOS uses 3.30 which deprecates FetchContent_Populate in favor of FetchContent_MakeAvailable,
# but we're using 3.13.4 on Linux, which doesn't have FetchContent_MakeAvailable

if(POLICY CMP0169)
    cmake_policy(SET CMP0169 OLD)
endif()

# ******************************************************
# Project definition
# ******************************************************

include("${CMAKE_CURRENT_LIST_DIR}/build/cmake/DdVersion.cmake")
# Only a toolchain read by project() may report itself as loaded. Discard
# stale or command-line cache entries before each configure.
foreach(marker IN ITEMS GLIBC217_TOOLCHAIN_LOADED MUSL_TOOLCHAIN_LOADED UNIVERSAL_TOOLCHAIN_LOADED)
    unset(${marker} CACHE)
    set(${marker} OFF)
endforeach()
project("Datadog.APM.Native" VERSION ${DD_VERSION})

# ******************************************************
# Environment detection
# ******************************************************

option(BUILD_UNIVERSAL_BINARIES "Build the Universal loader and wrapper" ${UNIVERSAL_TOOLCHAIN_LOADED})
message(STATUS "Building Universal loader and wrapper: ${BUILD_UNIVERSAL_BINARIES}")

# All three Linux toolchains use Clang. Only Glibc217 and Musl use GCC's
# runtime layout (libstdc++ and libgcc); Universal uses libc++ and compiler-rt.
if (GLIBC217_TOOLCHAIN_LOADED OR MUSL_TOOLCHAIN_LOADED)
    set(USE_GCC_SYSROOT ON)
else()
    set(USE_GCC_SYSROOT OFF)
endif()

if ((GLIBC217_TOOLCHAIN_LOADED AND MUSL_TOOLCHAIN_LOADED) OR (UNIVERSAL_TOOLCHAIN_LOADED AND USE_GCC_SYSROOT))
    message(FATAL_ERROR "The Glibc217, Musl and Universal toolchains are mutually exclusive. "
                        "Select a single CMAKE_TOOLCHAIN_FILE.")
endif()

if (BUILD_UNIVERSAL_BINARIES AND NOT UNIVERSAL_TOOLCHAIN_LOADED)
    message(FATAL_ERROR "BUILD_UNIVERSAL_BINARIES=ON requires the Universal toolchain. "
                        "Configure a clean build directory with -DCMAKE_TOOLCHAIN_FILE=build/cmake/Universal.cmake.<arch>.")
elseif (UNIVERSAL_TOOLCHAIN_LOADED AND NOT BUILD_UNIVERSAL_BINARIES)
    message(FATAL_ERROR "The Universal toolchain requires BUILD_UNIVERSAL_BINARIES=ON.")
endif()

# libdatadog, the profiler and the Linux API wrapper choose musl or glibc from the IsAlpine
# environment variable (set by the Alpine and Universal builders): it must match the
# sysroot toolchain, or a musl build would link the glibc libdatadog (and the reverse).
if (DEFINED ENV{IsAlpine} AND "$ENV{IsAlpine}" MATCHES "true")
    set(_dd_is_alpine_env ON)
else()
    set(_dd_is_alpine_env OFF)
endif()
if (((MUSL_TOOLCHAIN_LOADED OR UNIVERSAL_TOOLCHAIN_LOADED) AND NOT _dd_is_alpine_env)
    OR (GLIBC217_TOOLCHAIN_LOADED AND _dd_is_alpine_env))
    message(FATAL_ERROR "The sysroot toolchain does not match the IsAlpine environment variable "
                        "(IsAlpine='$ENV{IsAlpine}'): set IsAlpine=true with Musl.cmake.* or Universal.cmake.*, and "
                        "unset it with Glibc217.cmake.*.")
endif()

# Centralized C++ stdlib flag. Empty under USE_GCC_SYSROOT (the toolchain files already
# control header search and linking; -stdlib=libstdc++ on top triggers warnings).
if (USE_GCC_SYSROOT)
    set(DD_CXX_STDLIB_COMPILE_OPTIONS "")
    # Developer Toolset 10/11 and gcc 12 provide std::filesystem in libstdc++.a. Do not
    # request the legacy libstdc++fs.a: it is not harvested and the linker could
    # silently fall back to the build image's own archive.
    set(DD_CXX_FILESYSTEM_LIBRARIES "")
else()
    set(DD_CXX_STDLIB_COMPILE_OPTIONS -stdlib=libstdc++)
    # Preserve support for older non-sysroot toolchains where filesystem was
    # still shipped as a separate archive.
    set(DD_CXX_FILESYSTEM_LIBRARIES stdc++fs)
endif()

if (CMAKE_TOOLCHAIN_FILE)
    message(STATUS "Using toolchain file ${CMAKE_TOOLCHAIN_FILE}")
endif()

# Detect stale build directory: CMake only sources a toolchain file on first configure.
# Re-running with -DCMAKE_TOOLCHAIN_FILE on an existing cache silently ignores it.
if ((CMAKE_TOOLCHAIN_FILE MATCHES "Universal[.]cmake" AND NOT UNIVERSAL_TOOLCHAIN_LOADED)
    OR (CMAKE_TOOLCHAIN_FILE MATCHES "Glibc217" AND NOT GLIBC217_TOOLCHAIN_LOADED)
    OR (CMAKE_TOOLCHAIN_FILE MATCHES "Musl[.]cmake" AND NOT MUSL_TOOLCHAIN_LOADED))
    message(FATAL_ERROR
        "CMAKE_TOOLCHAIN_FILE is set to '${CMAKE_TOOLCHAIN_FILE}' but that file was never "
        "sourced, so NONE of its sysroot compile/link flags are in effect. This happens "
        "when a toolchain file is added to a build directory that was already configured "
        "without one - CMake accepts the variable but silently ignores the file. Left "
        "unchecked this produces a binary that links against the build host's own libc and "
        "still builds successfully, so delete the build directory (${CMAKE_BINARY_DIR}) and "
        "configure it again from scratch.")
endif()

if (GLIBC217_TOOLCHAIN_LOADED)
    include(CheckIncludeFileCXX)
    check_include_file_cxx("sys/single_threaded.h" GLIBC217_HAS_SINGLE_THREADED_HEADER)
    if (GLIBC217_HAS_SINGLE_THREADED_HEADER)
        message(FATAL_ERROR
            "The glibc 2.17 build can see <sys/single_threaded.h>, which was introduced "
            "after glibc 2.17. CMAKE_SYSROOT must resolve C headers exclusively from the "
            "harvested CentOS 7 SDK.")
    endif()
endif()

# Same guard for musl: Alpine's clang adds <sysroot>/usr/include/fortify to the include path, and
# build-base installs fortify-headers on the Alpine 3.24 host, but the harvested sysroot has none.
if (MUSL_TOOLCHAIN_LOADED)
    include(CheckIncludeFileCXX)
    check_include_file_cxx("fortify-headers.h" MUSL_SYSROOT_HAS_FORTIFY_HEADERS)
    if (MUSL_SYSROOT_HAS_FORTIFY_HEADERS)
        message(FATAL_ERROR
            "The musl build can see <fortify-headers.h>, which only exists on the Alpine 3.24 host. "
            "CMAKE_SYSROOT must resolve C headers exclusively from the harvested musl sysroot.")
    endif()
endif()

SET(OSX_ARCH ${CMAKE_OSX_ARCHITECTURES})

# Detect architecture
if (OSX_ARCH STREQUAL x86_64)
    message(STATUS "Architecture is x64/AMD64 configured by CMAKE_OSX_ARCHITECTURES")
    SET(ISAMD64 true)
elseif (OSX_ARCH STREQUAL arm64)
    message(STATUS "Architecture is ARM64 configured by CMAKE_OSX_ARCHITECTURES")
    SET(ISARM64 true)
elseif (CMAKE_SYSTEM_PROCESSOR STREQUAL x86_64 OR CMAKE_SYSTEM_PROCESSOR STREQUAL amd64)
    message(STATUS "Architecture is x64/AMD64")
    SET(ISAMD64 true)
    SET(OSX_ARCH "x86_64")
elseif (CMAKE_SYSTEM_PROCESSOR STREQUAL x86 OR CMAKE_SYSTEM_PROCESSOR STREQUAL i686)
    message(STATUS "Architecture is x86")
    SET(ISX86 true)
elseif (CMAKE_SYSTEM_PROCESSOR STREQUAL aarch64 OR CMAKE_SYSTEM_PROCESSOR STREQUAL arm64)
    message(STATUS "Architecture is ARM64")
    SET(ISARM64 true)
    SET(OSX_ARCH "arm64")
elseif (CMAKE_SYSTEM_PROCESSOR STREQUAL armv7l OR CMAKE_SYSTEM_PROCESSOR STREQUAL arm)
    message(STATUS "Architecture is ARM")
    SET(ISARM true)
endif()

# Detect operating system
if (CMAKE_SYSTEM_NAME MATCHES "Windows")
    message(FATAL_ERROR "Windows builds are not supported using CMAKE. Please use Visual Studio")
    SET(ISWINDOWS true)
elseif (CMAKE_SYSTEM_NAME MATCHES "Linux")
    message(STATUS "Preparing Linux build")
    SET(ISLINUX true)
elseif (CMAKE_SYSTEM_NAME MATCHES "Darwin")
    message(STATUS "Preparing macOS build")
    SET(ISMACOS true)
endif()

# Detect bitness of the build
if (CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(STATUS "Setting compilation for 64bits processor")
    SET(BIT64 true)
endif()

SET(DOTNET_TRACER_REPO_ROOT_PATH ${CMAKE_CURRENT_SOURCE_DIR})

LIST(APPEND CMAKE_MODULE_PATH "${CMAKE_CURRENT_LIST_DIR}/build/cmake")

find_package(Coreclr REQUIRED)
message(STATUS "Coreclr files ")

find_package(Re2 REQUIRED)
message(STATUS "Re2 library " ${RE2_VERSION})

find_package(Spdlog REQUIRED)
message(STATUS "Spdlog headers")

find_package(ManagedLoader REQUIRED)
message(STATUS "Tracer Managed Loader")

find_package(Libunwind REQUIRED)
message(STATUS "Libunwind library " ${LIBUNWIND_VERSION})

find_package(Libdatadog REQUIRED)
message(STATUS "Libdatadog library " ${LIBDATADOG_VERSION})

find_package(GoogleTest REQUIRED)
message(STATUS "GoogleTest library")

find_package(PPDB REQUIRED)
message(STATUS "PPDB library")

# Defined once here (not per-subdirectory) to avoid duplicate target names in a single configure.
if (BUILD_UNIVERSAL_BINARIES)
    find_package(GlibcCompat REQUIRED)
    message(STATUS "Glibc Compat objects")
endif()

add_subdirectory(tracer)

# profiler cannot be built on MacOS (yet)
if (NOT ISMACOS)
    add_subdirectory(profiler)
endif()

add_subdirectory(shared)
