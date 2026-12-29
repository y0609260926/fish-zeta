cmake_minimum_required(VERSION 3.20)
project(FishPrecursorEngine LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

add_library(Fish.Precursor.Engine SHARED
    DllMain.cpp
    PrecursorEngineApi.h
    TelemetryEngine.h
    TelemetryEngine.cpp
)

target_compile_definitions(Fish.Precursor.Engine PRIVATE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    UNICODE
    _UNICODE
    FISH_PRECURSOR_ENGINE_EXPORTS
)

if(MSVC)
    target_compile_options(Fish.Precursor.Engine PRIVATE /W4 /permissive-)
endif()

target_link_libraries(Fish.Precursor.Engine PRIVATE
    dxgi
    pdh
    powrprof
    iphlpapi
)
