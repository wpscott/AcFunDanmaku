cmake_minimum_required(VERSION 3.20)

project(AcFunDanmuNativeExample LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(NOT CMAKE_BUILD_TYPE AND NOT CMAKE_CONFIGURATION_TYPES)
    set(CMAKE_BUILD_TYPE Release CACHE STRING "Build type" FORCE)
endif()

# Directory that holds the published AcFunDanmu.Native.dll/.so and its import library.
set(ACFUNDANMU_NATIVE_DIR "" CACHE PATH "Publish directory of AcFunDanmu.Native")

if(NOT ACFUNDANMU_NATIVE_DIR)
    if(WIN32)
        set(_default "${CMAKE_CURRENT_SOURCE_DIR}/../../artifacts/native/win-x64")
    elseif(APPLE)
        set(_default "${CMAKE_CURRENT_SOURCE_DIR}/../../artifacts/native/osx-x64")
    else()
        set(_default "${CMAKE_CURRENT_SOURCE_DIR}/../../artifacts/native/linux-x64")
    endif()

    set(ACFUNDANMU_NATIVE_DIR "${_default}" CACHE PATH "Publish directory of AcFunDanmu.Native" FORCE)
endif()

if(NOT EXISTS "${ACFUNDANMU_NATIVE_DIR}")
    message(FATAL_ERROR "AcFunDanmu.Native publish directory not found: ${ACFUNDANMU_NATIVE_DIR}. "
                        "Publish it first or pass -DACFUNDANMU_NATIVE_DIR=<dir>.")
endif()

find_library(ACFUNDANMU_NATIVE_LIBRARY
    NAMES AcFunDanmu.Native libAcFunDanmu.Native
    HINTS "${ACFUNDANMU_NATIVE_DIR}")

if(NOT ACFUNDANMU_NATIVE_LIBRARY)
    message(FATAL_ERROR "AcFunDanmu.Native import library not found in ${ACFUNDANMU_NATIVE_DIR}.")
endif()

add_executable(example native_client.cpp)

target_include_directories(example PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/../include")
target_link_libraries(example PRIVATE "${ACFUNDANMU_NATIVE_LIBRARY}")

# The executable needs the runtime next to it; the import library only covers linking.
if(WIN32)
    set(_native_runtime "${ACFUNDANMU_NATIVE_DIR}/AcFunDanmu.Native.dll")
else()
    get_filename_component(_native_runtime_name "${ACFUNDANMU_NATIVE_LIBRARY}" NAME)
    set(_native_runtime "${ACFUNDANMU_NATIVE_DIR}/${_native_runtime_name}")
endif()

add_custom_command(TARGET example POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different "${_native_runtime}" "$<TARGET_FILE_DIR:example>")

if(UNIX AND NOT APPLE)
    set_target_properties(example PROPERTIES BUILD_RPATH "$ORIGIN")
endif()
