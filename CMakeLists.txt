cmake_minimum_required(VERSION 3.20)
project(omnicom VERSION 0.0.1 LANGUAGES C)

if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Debug)
endif()

if(CMAKE_SIZEOF_VOID_P LESS 8)
  message(FATAL_ERROR "OmniCom needs 64-bit (ClankForth cells are 64-bit)")
endif()

# ClankForth as static lib (sibling checkout expected at ../clankforth)
set(CLANKFORTH_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../clankforth" CACHE PATH "ClankForth source tree")
if(NOT EXISTS "${CLANKFORTH_DIR}/CMakeLists.txt")
  message(FATAL_ERROR "ClankForth not found at ${CLANKFORTH_DIR}. Clone or set -DCLANKFORTH_DIR=...")
endif()
add_subdirectory("${CLANKFORTH_DIR}" "${CMAKE_BINARY_DIR}/clankforth")

add_executable(omnicom
  host/main.c
  host/serial.c
  host/tty.c
)
target_include_directories(omnicom PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/host")
target_link_libraries(omnicom PRIVATE clankforth)
set_target_properties(omnicom PROPERTIES C_STANDARD 11 C_STANDARD_REQUIRED ON C_EXTENSIONS ON)

if(CMAKE_C_COMPILER_ID MATCHES "GNU|Clang")
  target_compile_options(omnicom PRIVATE -Wall -Wextra -Wno-unused-parameter)
endif()

# Install is optional; default run is from build tree with OMNICOM_ROOT
