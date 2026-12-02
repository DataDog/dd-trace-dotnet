SET(LIBUNWIND_VERSION "v1.8.3-custom-4")

SET(LIBUNWIND_GIT_TAG 1e3629f07c6edbc1a85237dfb4d065248be22b0b)

# The prefix depends on the pin: when GIT_TAG changes, an existing build folder
# fetches and builds the new commit instead of reusing the old checkout.
string(SUBSTRING ${LIBUNWIND_GIT_TAG} 0 12 LIBUNWIND_SHORT_SHA)
SET(LIBUNWIND_PREFIX ${CMAKE_CURRENT_BINARY_DIR}/libunwind-${LIBUNWIND_SHORT_SHA})
SET(LIBUNWIND_BINARY_DIR ${LIBUNWIND_PREFIX}/src/libunwind-build)

set(LIBUNWIND_CFLAGS "-fPIC -O3 -g")
set(LIBUNWIND_CXXFLAGS "-fPIC -D_GLIBCXX_USE_CXX11_ABI=0 -O3 -g")
set(LIBUNWIND_TOOLCHAIN_CONFIGURE_ARGS)

set(LIBUNWIND_CC "${CMAKE_C_COMPILER}")
set(LIBUNWIND_CXX "${CMAKE_CXX_COMPILER}")

if (USE_GLIBC217_SYSROOT OR USE_MUSL_SYSROOT)
    # Autoconf probes and the subsequent make do not inherit CMake's toolchain
    # settings. Keep compilation and feature detection on the same compiler target,
    # C++ headers, and link sysroot (glibc 2.17 or musl) as the parent native build.
    #
    # Libtool's shared-library link keeps an allowlist of flags (LDFLAGS' -B is
    # not on it) and then asks clang for crtbeginS.o. Without -B, clang passes
    # the bare filename to the linker. Ubuntu 22.04 happened to have that file next to
    # the host GCC; Ubuntu 26.04 does not. -B has to be part of CC/CXX.
    if (USE_GLIBC217_SYSROOT)
        set(LIBUNWIND_TOOLCHAIN_LIB "${GLIBC217_TOOLCHAIN_LIB}")
    else()
        set(LIBUNWIND_TOOLCHAIN_LIB "${MUSL_TOOLCHAIN_LIB}")
    endif()
    if (NOT LIBUNWIND_TOOLCHAIN_LIB)
        message(FATAL_ERROR "USE_GLIBC217_SYSROOT or USE_MUSL_SYSROOT is set but GLIBC217_TOOLCHAIN_LIB/MUSL_TOOLCHAIN_LIB is empty. "
                            "The toolchain file should point it at the directory containing crtbeginS.o and libgcc.")
    endif()
    set(LIBUNWIND_SYSROOT_FLAG "--sysroot=${CMAKE_SYSROOT}")
    set(LIBUNWIND_CC "${CMAKE_C_COMPILER} -B${LIBUNWIND_TOOLCHAIN_LIB}")
    set(LIBUNWIND_CXX "${CMAKE_CXX_COMPILER} -B${LIBUNWIND_TOOLCHAIN_LIB}")
    set(LIBUNWIND_CFLAGS "${CMAKE_C_FLAGS} ${LIBUNWIND_SYSROOT_FLAG} --target=${CMAKE_C_COMPILER_TARGET} ${LIBUNWIND_CFLAGS}")
    set(LIBUNWIND_CXXFLAGS "${CMAKE_CXX_FLAGS} ${LIBUNWIND_SYSROOT_FLAG} --target=${CMAKE_CXX_COMPILER_TARGET} ${LIBUNWIND_CXXFLAGS}")
    string(STRIP "${LIBUNWIND_CFLAGS}" LIBUNWIND_CFLAGS)
    string(STRIP "${LIBUNWIND_CXXFLAGS}" LIBUNWIND_CXXFLAGS)
    if (USE_GLIBC217_SYSROOT)
        # CentOS 7 headers predate NT_ARM_PAC_MASK. 0x406 is that Linux note type.
        # Defining it here compiles PAC stripping into libunwind. The musl headers define it.
        set(LIBUNWIND_CFLAGS "${LIBUNWIND_CFLAGS} -DNT_ARM_PAC_MASK=0x406")
    endif()
    list(APPEND LIBUNWIND_TOOLCHAIN_CONFIGURE_ARGS
        "LDFLAGS=${CMAKE_EXE_LINKER_FLAGS} ${LIBUNWIND_SYSROOT_FLAG}")
endif()

ExternalProject_Add(libunwind
    GIT_REPOSITORY https://github.com/DataDog/libunwind.git
    PREFIX ${LIBUNWIND_PREFIX}
    GIT_TAG ${LIBUNWIND_GIT_TAG}
    GIT_PROGRESS false
    INSTALL_COMMAND ""
    UPDATE_COMMAND ""
    CONFIGURE_COMMAND ""
    # Pass CC/CXX explicitly — autoconf's default PATH-search may pick a different compiler.
    BUILD_COMMAND autoreconf -i <SOURCE_DIR> &&
                  <SOURCE_DIR>/configure
                  "CC=${LIBUNWIND_CC}"
                  "CXX=${LIBUNWIND_CXX}"
                  "CFLAGS=${LIBUNWIND_CFLAGS}"
                  "CXXFLAGS=${LIBUNWIND_CXXFLAGS}"
                  ${LIBUNWIND_TOOLCHAIN_CONFIGURE_ARGS}
                  --disable-minidebuginfo
                  --disable-zlibdebuginfo
                  --disable-tests &&
                  make -j$(nproc)
    BUILD_ALWAYS false
    BUILD_BYPRODUCTS ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind-${CMAKE_SYSTEM_PROCESSOR}.a
                     ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind.a
                     ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind-ptrace.a
                     ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind-dwarf-common.a
                     ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind-dwarf-generic.a
)


add_library(libunwind-lib INTERFACE)

target_include_directories(libunwind-lib INTERFACE
    ${LIBUNWIND_PREFIX}/src/libunwind-build/include
    ${LIBUNWIND_PREFIX}/src/libunwind/include
)

target_link_libraries(libunwind-lib INTERFACE
    ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind-${CMAKE_SYSTEM_PROCESSOR}.a
    ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind.a
    ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind-ptrace.a
    ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind-dwarf-common.a
    ${LIBUNWIND_BINARY_DIR}/src/.libs/libunwind-dwarf-generic.a
)

add_dependencies(libunwind-lib libunwind)
