cmake_minimum_required(VERSION 3.20)
project(FishZetaConcertante LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

add_library(FishZeta.Concertante SHARED
    DllMain.cpp
    DesktopFilterHook.cpp
    Laboratories/FencesLayoutEngine.cpp
    SharedProtocol.h
    DesktopFilterHook.h
    Laboratories/FencesLayoutEngine.h
)

target_compile_definitions(FishZeta.Concertante PRIVATE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    UNICODE
    _UNICODE
)

if(MSVC)
    target_compile_options(FishZeta.Concertante PRIVATE /W4 /permissive-)
endif()

target_link_libraries(FishZeta.Concertante PRIVATE
    comctl32
    ole32
    oleaut32
    shell32
    shlwapi
    user32
    uuid
)
