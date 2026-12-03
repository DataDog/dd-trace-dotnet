include(GoogleTest)
# ******************************************************
# Compiler options
# ******************************************************
set(CMAKE_CXX_STANDARD 20)

# Sets compiler options
add_compile_options(-std=c++20 -fms-extensions)
add_compile_options(-DPAL_STDCPP_COMPAT -DPLATFORM_UNIX -DUNICODE)
add_compile_options(-Wno-invalid-noreturn -Wno-macro-redefined -Wc++20-extensions)

if(ISLINUX)
    add_compile_options(${DD_CXX_STDLIB_COMPILE_OPTIONS} -DLINUX -Wno-pragmas)
    find_package(Threads REQUIRED)
endif()

if (BIT64)
    add_compile_options(-DBIT64)
    add_compile_options(-DHOST_64BIT)
endif()

if (ISAMD64)
    add_compile_options(-DAMD64)
elseif (ISX86)
    add_compile_options(-DBX86)
elseif (ISARM64)
    add_compile_options(-DARM64)
elseif (ISARM)
    add_compile_options(-DARM)
endif()

# RUN_ASAN/RUN_UBSAN are declared as options() in the sibling
# Datadog.Tracer.Native.static target's CMakeLists.txt and reused here via
# CMake's cache -- default OFF, so this has no effect on a normal build.
if (ISLINUX AND RUN_ASAN)
    add_compile_options(-g -fsanitize=address -fno-omit-frame-pointer -DDD_SANITIZERS)
endif()

if (ISLINUX AND RUN_UBSAN)
    add_compile_options(-fsanitize=undefined -g -fno-omit-frame-pointer -fno-sanitize-recover=all -DDD_SANITIZERS)
endif()

SET(TEST_EXECUTABLE_NAME "Datadog.Tracer.Native.Tests")
# Set output folders. Don't use CACHE as variable name is reused across projects.
SET(OUTPUT_BIN_DIR "${CMAKE_SOURCE_DIR}/artifacts/native-bin/Datadog.Tracer.Native.Tests")

SET(TEST_OUTPUT_DIR ${OUTPUT_BIN_DIR}/)
SET(CMAKE_ARCHIVE_OUTPUT_DIRECTORY ${TEST_OUTPUT_DIR})
SET(CMAKE_LIBRARY_OUTPUT_DIRECTORY ${TEST_OUTPUT_DIR})
SET(CMAKE_RUNTIME_OUTPUT_DIRECTORY ${TEST_OUTPUT_DIR})


add_executable(${TEST_EXECUTABLE_NAME}
    pch.cpp
    integration_test.cpp
    version_struct_test.cpp
    dd_version_test.cpp
    iast_util_test.cpp
    il_rewriter_eh_sort_test.cpp
    dataflow_test.cpp
    string_test.cpp
	util_test.cpp
    signature_builder_test.cpp
    runtime_async_test.cpp
    rejit_concurrency_test.cpp
    test_link_stubs.cpp
    otel_thread_ctx_test.cpp
    ../../src/Datadog.Tracer.Native/otel_thread_ctx.cpp
)

# Define directories includes
target_include_directories(${TEST_EXECUTABLE_NAME}
    PUBLIC ${googletest_SOURCE_DIR}/googlemock/include
)

# The semver from version.props as a string literal, so dd_version_test.cpp can check that dd_version.h
# produces the same value. Test-only: production code derives it from the DD_VERSION_* definitions.
target_compile_definitions(${TEST_EXECUTABLE_NAME} PRIVATE DD_EXPECTED_SEMANTIC_VERSION="${DD_SEMANTIC_VERSION}")

add_dependencies(${TEST_EXECUTABLE_NAME} gtest Datadog.Tracer.Native.static coreclr)

if (ISLINUX AND RUN_ASAN)
    target_link_libraries(${TEST_EXECUTABLE_NAME} -fsanitize=address)
endif()

if (ISLINUX AND RUN_UBSAN)
    target_link_libraries(${TEST_EXECUTABLE_NAME} -fsanitize=undefined)
endif()

target_link_libraries(${TEST_EXECUTABLE_NAME}
  Datadog.Tracer.Native.static
  coreclr
  gtest_main
  -static-libgcc
  -static-libstdc++
  ${DD_CXX_FILESYSTEM_LIBRARIES}
  -Wc++20-extensions
)

if(ISLINUX)
  target_link_libraries(${TEST_EXECUTABLE_NAME} Threads::Threads)
endif()

gtest_discover_tests(${TEST_EXECUTABLE_NAME})
