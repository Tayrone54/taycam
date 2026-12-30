cmake_minimum_required(VERSION 3.20)

project(TayCamVirtualCamera LANGUAGES CXX)

# DLL COM 64-bit do filtro DirectShow "TayCam". Compila com MSVC no
# windows-latest (build-portable.ps1) e no PC do usuário com Visual Studio
# Build Tools. Runtime estático (/MT): a DLL é carregada dentro de
# Discord/Zoom/OBS/navegador e não pode depender do VC++ Redistributable
# estar instalado na versão certa.
if(NOT WIN32)
    message(FATAL_ERROR "TayCamVirtualCamera só compila no Windows (DirectShow).")
endif()
if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "TayCamVirtualCamera precisa ser 64-bit (x64): use -A x64.")
endif()

add_library(TayCamVirtualCamera SHARED
    src/TayCamVirtualCamera.cpp
    src/SharedFrameReader.cpp
    src/TayCamVirtualCamera.def
    shared/TayCamSharedFrame.h
    src/SharedFrameReader.h
)

target_compile_features(TayCamVirtualCamera PRIVATE cxx_std_17)
target_compile_definitions(TayCamVirtualCamera PRIVATE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    UNICODE
    _UNICODE
)

if(MSVC)
    target_compile_options(TayCamVirtualCamera PRIVATE /W4 /utf-8)
    set_property(TARGET TayCamVirtualCamera PROPERTY
        MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
endif()

# strmiids: CLSID_VideoInputDeviceCategory, MEDIASUBTYPE_NV12/RGB32,
# PIN_CATEGORY_CAPTURE etc. ole32/oleaut32/uuid: COM. advapi32: registro.
# winmm: reservado para temporização (link explícito, sem custo).
target_link_libraries(TayCamVirtualCamera PRIVATE
    strmiids
    ole32
    oleaut32
    uuid
    advapi32
    winmm
)

set_target_properties(TayCamVirtualCamera PROPERTIES
    OUTPUT_NAME "TayCamVirtualCamera"
    PREFIX ""
)
