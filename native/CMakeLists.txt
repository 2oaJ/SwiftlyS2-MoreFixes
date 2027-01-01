cmake_minimum_required(VERSION 3.20)
project(zed_fixes_native LANGUAGES CXX)

option(ZED_FIXES_BUILD_TESTS "Build offline C++23 unit and concurrency tests" ON)
option(ZED_FIXES_DEPLOY_TO_RESOURCES "Copy built zed_fixes_native binary to ../src/resources/native" ON)

function(zed_fixes_configure_target target_name)
    target_include_directories(${target_name} PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
        "${CMAKE_CURRENT_SOURCE_DIR}/src"
    )
    if(MSVC)
        target_compile_definitions(${target_name} PRIVATE
            WIN32
            WIN64
            NOMINMAX
            WIN32_LEAN_AND_MEAN
        )
        target_compile_options(${target_name} PRIVATE
            /W4 /WX /utf-8 /Zi
            $<$<CONFIG:Release>:/O2>
        )
        target_link_options(${target_name} PRIVATE /DEBUG)
    else()
        target_compile_options(${target_name} PRIVATE
            -Wall -Wextra -Werror
            -fvisibility=hidden -fvisibility-inlines-hidden
            $<$<CONFIG:Release>:-O3>
        )
    endif()
    target_compile_features(${target_name} PRIVATE cxx_std_23)
    set_target_properties(${target_name} PROPERTIES CXX_EXTENSIONS OFF)
endfunction()

add_library(zed_fixes_native SHARED
    src/fieldpath_engine.cpp
)
target_compile_definitions(zed_fixes_native PRIVATE ZED_FIXES_EXPORTS)
zed_fixes_configure_target(zed_fixes_native)
set_target_properties(zed_fixes_native PROPERTIES PREFIX "")

if(ZED_FIXES_DEPLOY_TO_RESOURCES)
    set(ZED_RESOURCES_NATIVE_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../src/resources/native")
    file(MAKE_DIRECTORY "${ZED_RESOURCES_NATIVE_DIR}")
    add_custom_command(TARGET zed_fixes_native POST_BUILD
        COMMAND "${CMAKE_COMMAND}" -E make_directory "${ZED_RESOURCES_NATIVE_DIR}"
        COMMAND "${CMAKE_COMMAND}" -E copy_if_different
            "$<TARGET_FILE:zed_fixes_native>"
            "${ZED_RESOURCES_NATIVE_DIR}/$<TARGET_FILE_NAME:zed_fixes_native>"
        COMMENT "Deploying $<TARGET_FILE_NAME:zed_fixes_native> to src/resources/native"
    )
endif()

if(ZED_FIXES_BUILD_TESTS)
    enable_testing()
    add_executable(fixes_native_tests
        tests/fixes_native_tests.cpp
        src/fieldpath_engine.cpp
    )
    target_compile_definitions(fixes_native_tests PRIVATE ZED_FIXES_EXPORTS)
    zed_fixes_configure_target(fixes_native_tests)
    add_test(NAME fixes_native_tests COMMAND fixes_native_tests)
endif()
