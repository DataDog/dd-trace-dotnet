cmake_minimum_required(VERSION 3.16)
project(ddcapture_core CXX)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
find_package(OpenSSL REQUIRED)

# The IIS POC core is compiled in place; sha256.cpp (Windows CNG) and pipeline_map.cpp (IIS only) are not.
set(IIS_CORE ${CMAKE_CURRENT_SOURCE_DIR}/../../iis-http-capture/module/src/core)
set(DDC_IIS_SOURCES ${IIS_CORE}/rule.cpp ${IIS_CORE}/json.cpp ${IIS_CORE}/utf8.cpp ${IIS_CORE}/filters.cpp
    ${IIS_CORE}/record.cpp ${IIS_CORE}/rf_status.cpp)
set(DDC_SOURCES mask.cpp breaking_line.cpp reason.cpp sha256_openssl.cpp record_v4.cpp capi.cpp)

add_library(ddcapture_core STATIC ${DDC_IIS_SOURCES} ${DDC_SOURCES})
target_include_directories(ddcapture_core PUBLIC ${IIS_CORE} ${CMAKE_CURRENT_SOURCE_DIR})
target_compile_options(ddcapture_core PRIVATE -Wall -Wextra -fno-rtti -fvisibility=hidden)
target_link_libraries(ddcapture_core PUBLIC OpenSSL::Crypto)
