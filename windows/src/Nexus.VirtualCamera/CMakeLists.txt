cmake_minimum_required(VERSION 3.22)
project(Nexus.VirtualCamera VERSION 0.1.0 LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(NOT WIN32)
    message(WARNING "Nexus.VirtualCamera COM DLL targets Windows 11 (build 22000+) x64. Only portable unit tests will be configured.")
endif()

add_library(nexus_vcam_core STATIC
    src/FrameProvider.cpp
)
target_include_directories(nexus_vcam_core PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)
if(MSVC)
    target_compile_options(nexus_vcam_core PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
    target_compile_definitions(nexus_vcam_core PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
else()
    target_compile_options(nexus_vcam_core PRIVATE -Wall -Wextra -Wpedantic)
endif()

if(WIN32 AND MSVC)
    if(CMAKE_SIZEOF_VOID_P EQUAL 8)
        set(NEXUS_VCAM_ARCH "x64")
    else()
        message(FATAL_ERROR "Nexus.VirtualCamera currently supports Windows x64 only.")
    endif()

    # Media Foundation virtual camera requires Windows 11 SDK (10.0.22000.0 or later).
    add_library(Nexus.VirtualCamera SHARED
        src/DllMain.cpp
        src/NexusMediaSource.cpp
        src/NexusMediaSourceActivate.cpp
        src/NexusMediaStream.cpp
        src/Nexus.VirtualCamera.def
    )
    target_link_libraries(Nexus.VirtualCamera PRIVATE
        nexus_vcam_core
        mfplat
        mf
        mfuuid
        mfsensorgroup
        ole32
        oleaut32
        advapi32
        user32
        runtimeobject
    )
    target_compile_options(Nexus.VirtualCamera PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_compile_definitions(Nexus.VirtualCamera PRIVATE
        UNICODE
        _UNICODE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        _WIN32_WINNT=0x0A00
        NTDDI_VERSION=0x0A00000B
        NEXUS_VCAM_EXPORTS
    )
    set_target_properties(Nexus.VirtualCamera PROPERTIES
        OUTPUT_NAME "Nexus.VirtualCamera"
        WINDOWS_EXPORT_ALL_SYMBOLS OFF
    )

    # Isolated Media Foundation H.264 decoder helper (loaded by Nexus Desktop, NOT Frame Server).
    add_library(Nexus.H264Decoder SHARED
        src/NexusH264Decoder.cpp
    )
    target_link_libraries(Nexus.H264Decoder PRIVATE
        mfplat
        mf
        mfuuid
        wmcodecdspuuid
        ole32
        oleaut32
    )
    target_compile_options(Nexus.H264Decoder PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_compile_definitions(Nexus.H264Decoder PRIVATE
        UNICODE
        _UNICODE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        _WIN32_WINNT=0x0A00
        NTDDI_VERSION=0x0A00000B
    )
    set_target_properties(Nexus.H264Decoder PROPERTIES
        OUTPUT_NAME "Nexus.H264Decoder"
    )

    add_executable(Nexus.VirtualCamera.Control
        src/VirtualCameraControl.cpp
    )
    target_include_directories(Nexus.VirtualCamera.Control PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
    )
    target_link_libraries(Nexus.VirtualCamera.Control PRIVATE
        mfplat
        mf
        mfuuid
        mfsensorgroup
        ole32
        advapi32
    )
    target_compile_options(Nexus.VirtualCamera.Control PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_compile_definitions(Nexus.VirtualCamera.Control PRIVATE
        UNICODE
        _UNICODE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        _WIN32_WINNT=0x0A00
        NTDDI_VERSION=0x0A00000B
    )

    add_executable(Nexus.VirtualCamera.SmokeTest
        tests/CameraSmokeTest.cpp
    )
    target_include_directories(Nexus.VirtualCamera.SmokeTest PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
    )
    target_link_libraries(Nexus.VirtualCamera.SmokeTest PRIVATE
        nexus_vcam_core
        mfplat
        mf
        mfreadwrite
        mfuuid
        ole32
    )
    target_compile_options(Nexus.VirtualCamera.SmokeTest PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_compile_definitions(Nexus.VirtualCamera.SmokeTest PRIVATE
        UNICODE
        _UNICODE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        _WIN32_WINNT=0x0A00
        NTDDI_VERSION=0x0A00000B
    )

    add_executable(Nexus.VirtualCamera.ActivationProbe
        tests/ActivationProbe.cpp
    )
    target_include_directories(Nexus.VirtualCamera.ActivationProbe PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
    )
    target_link_libraries(Nexus.VirtualCamera.ActivationProbe PRIVATE
        nexus_vcam_core
        mfplat
        mf
        mfuuid
        ole32
    )
    target_compile_options(Nexus.VirtualCamera.ActivationProbe PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_compile_definitions(Nexus.VirtualCamera.ActivationProbe PRIVATE
        UNICODE
        _UNICODE
        WIN32_LEAN_AND_MEAN
        NOMINMAX
        _WIN32_WINNT=0x0A00
        NTDDI_VERSION=0x0A00000B
    )
endif()

enable_testing()
add_executable(Nexus.VirtualCamera.Tests
    tests/NativeTests.cpp
)
target_link_libraries(Nexus.VirtualCamera.Tests PRIVATE nexus_vcam_core)
if(MSVC)
    target_compile_options(Nexus.VirtualCamera.Tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
else()
    target_compile_options(Nexus.VirtualCamera.Tests PRIVATE -Wall -Wextra -Wpedantic)
endif()
add_test(NAME Nexus.VirtualCamera.Tests COMMAND Nexus.VirtualCamera.Tests)
