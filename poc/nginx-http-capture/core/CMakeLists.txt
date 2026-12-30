cmake_minimum_required(VERSION 3.16)
project(ddcapture_core CXX)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
find_package(OpenSSL REQUIRED)

# The capture core is the module's own copy (the IIS POC carries a duplicate, by design).
set(DDC_IIS_SOURCES rule.cpp json.cpp utf8.cpp filters.cpp record.cpp rf_status.cpp)
set(DDC_SOURCES mask.cpp breaking_line.cpp reason.cpp sha256_openssl.cpp record_v4.cpp capi.cpp)

add_library(ddcapture_core STATIC ${DDC_IIS_SOURCES} ${DDC_SOURCES})
target_include_directories(ddcapture_core PUBLIC ${CMAKE_CURRENT_SOURCE_DIR})
target_compile_options(ddcapture_core PRIVATE -Wall -Wextra -fno-rtti -fvisibility=hidden)
target_link_libraries(ddcapture_core PUBLIC OpenSSL::Crypto)
