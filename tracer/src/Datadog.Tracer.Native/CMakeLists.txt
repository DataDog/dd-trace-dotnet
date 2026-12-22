cmake_minimum_required (VERSION 3.13.4)
cmake_policy(SET CMP0015 NEW)

# macOS uses 3.30 which deprecates FetchContent_Populate in favor of FetchContent_MakeAvailable,
# but we're using 3.13.4 on Linux, which doesn't have FetchContent_MakeAvailable

if(POLICY CMP0169)
    cmake_policy(SET CMP0169 OLD)
endif()

# ******************************************************
# Project definition
# ******************************************************

# DD_VERSION is set by build/cmake/DdVersion.cmake, which the root CMakeLists.txt includes,
# so configure CMake from the repository root rather than from this directory
project("Datadog.Tracer.Native" VERSION ${DD_VERSION})

option(RUN_ASAN "Build with Clang Address Sanitizer" OFF)
option(RUN_UBSAN "Build with Clang Undefined-Behavior Sanitizer" OFF)

message(STATUS "Run Clang Address Sanitizer: " ${RUN_ASAN})
message(STATUS "Run Clang Undefined-Behavior Sanitizer: " ${RUN_UBSAN})

# ******************************************************
# Environment detection
# ******************************************************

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

# ******************************************************
# Detect prerequisites
# ******************************************************

find_program(FOUND_GIT "git")
if (NOT FOUND_GIT)
    message(FATAL_ERROR "GIT is required to build the project")
else()
    message(STATUS "GIT was found")
endif()

find_program(FOUND_GCC gcc)
if (NOT FOUND_GCC)
    message(FATAL_ERROR "GCC is required to build the project's dependencies")
else()
    message(STATUS "GCC was found")
endif()

find_program(FOUND_CLANG clang)
if (NOT FOUND_CLANG)
    message(FATAL_ERROR "CLANG is required to build the project")
else()
    message(STATUS "CLANG was found")
endif()

find_program(FOUND_CLANGPP clang++)
if (NOT FOUND_CLANGPP)
    message(FATAL_ERROR "CLANG++ is required to build the project")
else()
    message(STATUS "CLANG++ was found")
endif()

if (ISLINUX)
    find_package(Threads REQUIRED)
endif()

# ******************************************************
# Output folders
# ******************************************************

# Set output folders. Don't use CACHE as variable name is reused across projects.
SET(OUTPUT_BIN_DIR "${CMAKE_SOURCE_DIR}/artifacts/native-bin/Datadog.Tracer.Native")
SET(OUTPUT_TMP_DIR ${CMAKE_BINARY_DIR}/tmp.${CMAKE_SYSTEM_NAME}_${CMAKE_SYSTEM_PROCESSOR})
SET(OUTPUT_DEPS_DIR ${CMAKE_BINARY_DIR}/deps)
FILE(MAKE_DIRECTORY ${OUTPUT_BIN_DIR})
FILE(MAKE_DIRECTORY ${OUTPUT_TMP_DIR})
FILE(MAKE_DIRECTORY ${OUTPUT_DEPS_DIR})

SET(CMAKE_ARCHIVE_OUTPUT_DIRECTORY ${OUTPUT_BIN_DIR})
SET(CMAKE_LIBRARY_OUTPUT_DIRECTORY ${OUTPUT_BIN_DIR})
SET(CMAKE_RUNTIME_OUTPUT_DIRECTORY ${OUTPUT_BIN_DIR})


# ******************************************************
# Compiler options
# ******************************************************

# Sets compiler options
add_compile_options(-std=c++20 -fPIC -fms-extensions -fvisibility=hidden -g)
add_compile_options(-DPAL_STDCPP_COMPAT -DPLATFORM_UNIX -DUNICODE)
add_compile_options(-Wno-invalid-noreturn -Wno-macro-redefined)
if (ISMACOS)
    add_compile_options(-stdlib=libc++ -DMACOS -Wno-pragma-pack -Wno-deprecated-declarations -Wno-deprecated-this-capture)
elseif(ISLINUX)
    # DD_CXX_STDLIB_COMPILE_OPTIONS is empty under USE_HARVESTED_SYSROOT - see the root
    # CMakeLists.txt for why.
    add_compile_options(${DD_CXX_STDLIB_COMPILE_OPTIONS} -DLINUX -Wno-pragmas)
endif()
if (BIT64)
    add_compile_options(-DBIT64 -DHOST_64BIT)
endif()
if (ISAMD64)
    add_compile_options(-DAMD64)
elseif (ISX86)
    add_compile_options(-DBX86 -DHOST_X86)
elseif (ISARM64)
    add_compile_options(-DARM64)
elseif (ISARM)
    add_compile_options(-DARM)
endif()

# Sanitizers are only wired up for the Linux CI jobs (see RUN_ASAN/RUN_UBSAN in
# .azure-pipelines/ultimate-pipeline.yml); RUN_ASAN/RUN_UBSAN default OFF so this
# has no effect on a normal build.
if (ISLINUX AND RUN_ASAN)
    add_compile_options(-g -fsanitize=address -fno-omit-frame-pointer -DDD_SANITIZERS)
endif()

if (ISLINUX AND RUN_UBSAN)
    add_compile_options(-fsanitize=undefined -g -fno-omit-frame-pointer -fno-sanitize-recover=all -DDD_SANITIZERS)

    # il_rewriter.cpp's by-design unaligned IL-buffer access is suppressed at the file
    # level (a #pragma clang attribute push/pop around its UNALIGNED-cast reads/writes),
    # not build-wide, so this build still catches a genuine alignment bug anywhere else.
    # See the comment there for why.

    # See the identical suppression (and its rationale) in
    # profiler/src/ProfilerEngine/Datadog.Profiler.Native.Linux/CMakeLists.txt:
    # on arm64 Linux the CLR exports typeinfo for its COM-interface
    # implementations, so UBSAN's vptr check fires on every call through an
    # ICorProfilerInfo*/ICorProfilerCallback* interface -- scattered across too
    # many call sites in this codebase to suppress individually, and any missed
    # site aborts under -fno-sanitize-recover=all. On x86_64 the CLR does not
    # export that typeinfo, so the check is silently skipped there already.
    if (ISARM64)
        add_compile_options(-fno-sanitize=vptr)
        add_link_options(-fno-sanitize=vptr)
    endif()
endif()

if (ISLINUX)
    # ------------------------------------------------------
    # Hardening: make sure no target in this project ever
    # requests an executable stack.  Without this, glibc ≥2.41
    # (Debian 13 "trixie", Fedora 40, etc.) rejects the shared
    # library with:
    #   "cannot enable executable stack as shared object requires"
    # ------------------------------------------------------
    # 1. Tell the assembler to emit a .note.GNU-stack note that
    #    marks the object as **non‑exec‑stack**.
    add_compile_options("$<$<COMPILE_LANGUAGE:ASM>:-Wa,--noexecstack>")
    # 2. Instruct the linker to *clear* any stray exec‑stack flag
    #    that might still be present when it produces the final ELF.
    add_link_options(-Wl,-z,noexecstack)
endif()

# ******************************************************
# Suppress Warning on MacOS
# ******************************************************

# Only necessary with cmake 3.19.x on macos
# See https://stackoverflow.com/questions/4929255/building-static-libraries-on-mac-using-cmake-and-gcc#answer-4953904

if (ISMACOS)
    SET(CMAKE_C_ARCHIVE_CREATE   "<CMAKE_AR> Scr <TARGET> <LINK_FLAGS> <OBJECTS>")
    SET(CMAKE_CXX_ARCHIVE_CREATE "<CMAKE_AR> Scr <TARGET> <LINK_FLAGS> <OBJECTS>")
    SET(CMAKE_C_ARCHIVE_FINISH   "<CMAKE_RANLIB> -no_warning_for_no_symbols -c <TARGET>")
    SET(CMAKE_CXX_ARCHIVE_FINISH "<CMAKE_RANLIB> -no_warning_for_no_symbols -c <TARGET>")
endif()

# ******************************************************
# Define static target
# ******************************************************
add_library("Datadog.Tracer.Native.static" STATIC
        class_factory.cpp
        clr_helpers.cpp
        cor_profiler_base.cpp
        cor_profiler.cpp
        il_rewriter_wrapper.cpp
        il_rewriter.cpp
        integration.cpp
        metadata_builder.cpp
        ${DOTNET_TRACER_REPO_ROOT_PATH}/shared/src/native-src/miniutf.cpp
        ${DOTNET_TRACER_REPO_ROOT_PATH}/shared/src/native-src/string.cpp
        ${DOTNET_TRACER_REPO_ROOT_PATH}/shared/src/native-src/util.cpp
        calltarget_tokens.cpp
        rejit_handler.cpp
        debugger_method_rewriter.cpp
        debugger_probes_instrumentation_requester.cpp
        debugger_rejit_handler_module_method.cpp
        debugger_rejit_preprocessor.cpp
        debugger_tokens.cpp
        rejit_preprocessor.cpp
        rejit_work_offloader.cpp
        runtime_async.cpp
        environment_variables_util.cpp
        method_rewriter.cpp
        tracer_tokens.cpp
        signature_builder.cpp
        debugger_environment_variables_util.cpp
        debugger_probes_tracker.cpp
        iast/aspect.cpp
        iast/aspect_filter.cpp
        iast/dataflow.cpp
        iast/dataflow_aspects.cpp
        iast/dataflow_il_analysis.cpp
        iast/dataflow_il_rewriter.cpp
        iast/hardcoded_secrets_method_analyzer.cpp
        iast/iast_util.cpp
        iast/method_analyzer.cpp
        iast/method_analyzers.cpp
        iast/method_info.cpp
        iast/module_info.cpp
        iast/signature_info.cpp
        iast/signature_types.cpp
        iast/string_literal_aspect_filter.cpp
        iast/string_optimization_aspect_filter.cpp
        fault_tolerant_envionrment_variables_util.cpp
        fault_tolerant_method_duplicator.cpp
        fault_tolerant_rewriter.cpp
        fault_tolerant_tokens.cpp
        fault_tolerant_tracker.cpp
        fault_tolerant_cor_profiler_function_control.cpp
        threadUtils.cpp
        function_control_wrapper.cpp
        tracer_handler_module_method.cpp
        tracer_integration_definition.cpp
        tracer_method_rewriter.cpp
        tracer_rejit_preprocessor.cpp
        Generated/generated_callsites.g.cpp
        Generated/generated_calltargets.g.cpp
)

set_target_properties("Datadog.Tracer.Native.static" PROPERTIES PREFIX "")
target_compile_definitions("Datadog.Tracer.Native.static" PUBLIC "-D_GLIBCXX_USE_CXX11_ABI=0")

if (ISLINUX AND RUN_UBSAN)
    target_link_libraries("Datadog.Tracer.Native.static" -fsanitize=undefined)
endif()

if (ISLINUX AND RUN_ASAN)
    target_link_libraries("Datadog.Tracer.Native.static" -fsanitize=address)
endif()

# Define linker libraries
if (ISMACOS)
    target_link_libraries("Datadog.Tracer.Native.static"
        managed-loader-objs
        coreclr
        re2-lib
        spdlog-headers
        ${CMAKE_DL_LIBS}
        ${GENERATED_OBJ_FILES}
    )
elseif(ISLINUX)
    target_link_libraries("Datadog.Tracer.Native.static"
        managed-loader-objs
        coreclr
        re2-lib
        spdlog-headers
        managed-loader-objs
        ${CMAKE_DL_LIBS}
        -static-libgcc
        -static-libstdc++
        -Wl,--build-id=sha1
    )
endif()

add_dependencies("Datadog.Tracer.Native.static" coreclr re2-lib spdlog-headers managed-loader-objs)

# ******************************************************
# Define shared target
# ******************************************************
if (ISMACOS)
    add_library("Datadog.Tracer.Native" SHARED
        dllmain.cpp
        interop.cpp
        otel_thread_ctx.cpp
    )
else()
    add_library("Datadog.Tracer.Native" SHARED
        dllmain.cpp
        interop.cpp
        otel_thread_ctx.cpp
    )
endif()

# otel_thread_ctx.cpp defines the `otel_thread_ctx_v1` ELF TLS symbol and owns each
# thread's record lifetime. It belongs to the SHARED target (not the static library) so
# the definition can never be dropped as an unreferenced archive member. OTEP 4947
# prefers the TLSDESC dialect but also supports traditional Global Dynamic, and requires
# readers to handle initial-exec/local-exec relaxation - and we access the TLS slot only
# while acquiring or destroying a record, so the dialect has no measurable cost either
# way. Ask for TLSDESC when the toolchain understands it, and fall back silently
# otherwise, since the flag depends on the clang version.
if (ISLINUX)
    include(CheckCXXCompilerFlag)
    if (ISARM64)
        SET(DD_TLS_DIALECT_FLAG "-mtls-dialect=desc")
    else()
        SET(DD_TLS_DIALECT_FLAG "-mtls-dialect=gnu2")
    endif()
    check_cxx_compiler_flag("${DD_TLS_DIALECT_FLAG}" DD_HAVE_TLS_DESC)
    if (DD_HAVE_TLS_DESC)
        message(STATUS "Using ${DD_TLS_DIALECT_FLAG} for otel_thread_ctx.cpp")
        set_source_files_properties(otel_thread_ctx.cpp PROPERTIES COMPILE_OPTIONS "${DD_TLS_DIALECT_FLAG}")
    else()
        message(STATUS "${DD_TLS_DIALECT_FLAG} unsupported; otel_thread_ctx_v1 will use Global Dynamic TLS")
    endif()
endif()
  
set_target_properties("Datadog.Tracer.Native" PROPERTIES PREFIX "")

# Define linker libraries
target_link_libraries("Datadog.Tracer.Native" "Datadog.Tracer.Native.static")

if (ISLINUX)
    target_link_libraries("Datadog.Tracer.Native" Threads::Threads)
endif()
