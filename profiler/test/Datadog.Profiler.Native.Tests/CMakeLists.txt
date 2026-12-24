include(GoogleTest)


# ******************************************************
# Compiler options
# ******************************************************
set(CMAKE_CXX_STANDARD 20)

# Sets compiler options
add_compile_options(-fPIC -fms-extensions)
add_compile_options(-DPAL_STDCPP_COMPAT -DPLATFORM_UNIX -DUNICODE)
add_compile_options(-Wno-invalid-noreturn -Wno-macro-redefined -Wc++20-extensions -DDD_TEST)

target_compile_options(Datadog.Profiler.Native.static PRIVATE -DDD_TEST)

if (IS_ALPINE)
    add_compile_options(-DDD_ALPINE)
endif()

if (RUN_ASAN)
    add_compile_options(-g -fsanitize=address -fno-omit-frame-pointer -DDD_SANITIZERS)
endif()

if (RUN_UBSAN)
    add_compile_options(-fsanitize=undefined -g -fno-omit-frame-pointer -fno-sanitize-recover=all -DDD_SANITIZERS)
endif()

if (RUN_TSAN)
    # DD_SANITIZE_THREAD (distinct from the general DD_SANITIZERS flag shared
    # with ASAN/UBSAN) gates TSAN-only annotations (see SpinningMutex.hpp /
    # ReaderWriterSpinningMutex.hpp) that call into libtsan's __tsan_mutex_* API.
    # Those symbols only exist when actually linked with -fsanitize=thread, so
    # this must NOT be defined under ASAN/UBSAN-only builds.
    add_compile_options(-fsanitize=thread -g -fno-omit-frame-pointer -DDD_SANITIZERS -DDD_SANITIZE_THREAD)
endif()

if(ISLINUX)
    add_compile_options(${DD_CXX_STDLIB_COMPILE_OPTIONS} -DLINUX -Wno-pragmas)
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

SET(TEST_EXECUTABLE_NAME "Datadog.Profiler.Native.Tests")
SET(PROFILER_SHARED ${CMAKE_CURRENT_SOURCE_DIR}/../../src/ProfilerEngine/Datadog.Profiler.Native)

SET(TEST_OUTPUT_DIR ${OUTPUT_BUILD_DIR}/bin/${TEST_EXECUTABLE_NAME})
SET(CMAKE_ARCHIVE_OUTPUT_DIRECTORY ${TEST_OUTPUT_DIR})
SET(CMAKE_LIBRARY_OUTPUT_DIRECTORY ${TEST_OUTPUT_DIR})
SET(CMAKE_RUNTIME_OUTPUT_DIRECTORY ${TEST_OUTPUT_DIR})

FILE(GLOB PROFILER_NATIVE_TEST_SRC CONFIGURE_DEPENDS "*.cpp")

add_executable(${TEST_EXECUTABLE_NAME}
    ${PROFILER_NATIVE_TEST_SRC}
    ${PROFILER_SHARED}/ReferenceChainTraverser.cpp
    ../../src/ProfilerEngine/Datadog.Profiler.Native.Linux/OsSpecificApi.cpp
)

# DD_TEST is also defined on Datadog.Profiler.Native.static. Record edges only in this executable.
set_source_files_properties(${PROFILER_SHARED}/ReferenceChainTraverser.cpp PROPERTIES COMPILE_DEFINITIONS DD_TEST_REFERENCE_EDGES)

target_compile_options(Datadog.Profiler.Native.Tests PRIVATE -Wc++20-extensions)

# Define directories includes
target_include_directories(${TEST_EXECUTABLE_NAME}
    PUBLIC ../../src/ProfilerEngine/Datadog.Profiler.Native
    PUBLIC ${googletest_SOURCE_DIR}/googlemock/include
)

add_dependencies(${TEST_EXECUTABLE_NAME} gmock gtest Datadog.Profiler.Native.static libunwind)

if (RUN_ASAN)
    target_link_libraries(${TEST_EXECUTABLE_NAME} -fsanitize=address)
endif()

if (RUN_UBSAN)
    target_link_libraries(${TEST_EXECUTABLE_NAME} -fsanitize=undefined)
endif()

if (RUN_TSAN)
    target_link_libraries(${TEST_EXECUTABLE_NAME} -fsanitize=thread)
endif()

target_link_libraries(${TEST_EXECUTABLE_NAME}
  Datadog.Profiler.Native.static
  gtest_main
  gmock_main
  -static-libgcc
  -static-libstdc++
  ${DD_CXX_FILESYSTEM_LIBRARIES}
)

gtest_discover_tests(${TEST_EXECUTABLE_NAME})
