# SPDX-License-Identifier: GPL-3.0-only
cmake_minimum_required(VERSION 3.16)
project(rdpsync_freerdp C)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

find_package(PkgConfig REQUIRED)
pkg_check_modules(FREERDP REQUIRED freerdp3 freerdp-client3 winpr3)
find_package(OpenSSL REQUIRED)
find_package(Threads REQUIRED)

add_library(rdpsync_freerdp SHARED
    freerdp_linux_bridge.c
)

target_include_directories(rdpsync_freerdp PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}
    ${FREERDP_INCLUDE_DIRS}
)

target_link_directories(rdpsync_freerdp PRIVATE
    ${FREERDP_LIBRARY_DIRS}
)

target_compile_options(rdpsync_freerdp PRIVATE
    -Wall
    -Wextra
    -Werror
    -Wno-deprecated-declarations
    -O2
    -fvisibility=hidden
)

target_link_libraries(rdpsync_freerdp PRIVATE
    ${FREERDP_LIBRARIES}
    OpenSSL::Crypto
    OpenSSL::SSL
    Threads::Threads
)

set_target_properties(rdpsync_freerdp PROPERTIES
    OUTPUT_NAME "rdpsync_freerdp"
    PREFIX "lib"
)
