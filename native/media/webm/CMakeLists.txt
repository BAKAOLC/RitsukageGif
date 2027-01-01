cmake_minimum_required(VERSION 3.24)
project(RitsukageCodecs LANGUAGES C)
include(FetchContent)

# Build only the VP9 real-time encoder and the Opus objects linked by the writer.
# Nothing from the configure toolchain is needed by the application.
function(fetch name url digest)
    FetchContent_Declare(${name} URL "${url}" URL_HASH SHA256=${digest}
        DOWNLOAD_EXTRACT_TIMESTAMP TRUE SOURCE_SUBDIR no-subproject TIMEOUT 80)
    FetchContent_MakeAvailable(${name})
    set(${name} "${${name}_SOURCE_DIR}" PARENT_SCOPE)
endfunction()

fetch(vpx_src https://codeload.github.com/webmproject/libvpx/tar.gz/refs/tags/v1.17.0
    1020f184046187baa2985dbde38e0691f49c44088bca7a1842b0236c6081dc0a)
fetch(opus_src https://codeload.github.com/xiph/opus/tar.gz/refs/tags/v1.6.1
    bf0b97ec7a65890b8db90ef94c4d6c18de12584c3085031953a10986f5917745)

set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib")
set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY_RELEASE "${CMAKE_ARCHIVE_OUTPUT_DIRECTORY}")
set(CMAKE_C_VISIBILITY_PRESET hidden)
set(CMAKE_MSVC_RUNTIME_LIBRARY MultiThreaded)
set(OPUS_PACKAGE_VERSION 1.6.1)
set(OPUS_STATIC_RUNTIME ON CACHE BOOL "")
add_subdirectory("${opus_src}" opus EXCLUDE_FROM_ALL)
if(CMAKE_C_COMPILER_ID STREQUAL "MSVC")
    # Opus 1.6.1 also sets the clang-only flag for the MSVC intrinsics.
    get_target_property(files opus SOURCES)
    foreach(file IN LISTS files)
        if(file MATCHES "_sse4_1\\.c$")
            cmake_path(ABSOLUTE_PATH file BASE_DIRECTORY "${opus_src}")
            set_source_files_properties("${file}" TARGET_DIRECTORY opus PROPERTIES COMPILE_FLAGS "")
        endif()
    endforeach()
endif()

set(work "${CMAKE_BINARY_DIR}/vpx")
file(MAKE_DIRECTORY "${work}")
file(RELATIVE_PATH src "${work}" "${vpx_src}")
set(options --disable-examples --disable-tools --disable-docs --disable-unit-tests
    --disable-vp8 --disable-vp9-decoder --disable-vp9-highbitdepth --disable-webm-io
    --disable-libyuv --disable-postproc --enable-realtime-only --disable-dependency-tracking --enable-pic)
if(WIN32)
    find_package(Git REQUIRED)
    get_filename_component(git_bin "${GIT_EXECUTABLE}" DIRECTORY)
    get_filename_component(git_root "${git_bin}/.." ABSOLUTE)
    find_program(shell sh HINTS "${git_root}/usr/bin" REQUIRED NO_DEFAULT_PATH)
    fetch(msys_make https://repo.msys2.org/msys/x86_64/make-4.4.1-2-x86_64.pkg.tar.zst
        2408af61717dae87b00c855b132769a125c708907fc94a46bb16dae076113e5c)
    set(make "${msys_make}/usr/bin/make.exe")
    set(ENV{PATH} "${git_root}/usr/bin;${msys_make}/usr/bin;$ENV{PATH}")
    list(APPEND options --enable-static-msvcrt --enable-external-build)
    if(CMAKE_GENERATOR_PLATFORM STREQUAL "ARM64")
        list(APPEND options --target=arm64-win64-vs17 --disable-sve --disable-sve2)
    else()
        fetch(nasm https://www.nasm.us/pub/nasm/releasebuilds/2.16.03/win64/nasm-2.16.03-win64.zip
            3ee4782247bcb874378d02f7eab4e294a84d3d15f3f6ee2de2f47a46aa7226e6)
        list(APPEND options --target=x86_64-win64-vs17 --as=nasm --disable-avx512)
        set(assembly vpx_config.asm)
    endif()
else()
    find_program(shell sh REQUIRED)
    find_program(make make REQUIRED)
    set(ENV{MACOSX_DEPLOYMENT_TARGET} "${CMAKE_OSX_DEPLOYMENT_TARGET}")
    find_program(assembler NAMES nasm yasm)
    if(CMAKE_OSX_ARCHITECTURES STREQUAL "x86_64" AND NOT assembler)
        list(APPEND options --target=generic-gnu)
    else()
        list(APPEND options --target=${CMAKE_OSX_ARCHITECTURES}-darwin22-gcc)
    endif()
endif()

execute_process(COMMAND "${shell}" "${src}/configure" ${options}
    WORKING_DIRECTORY "${work}" COMMAND_ERROR_IS_FATAL ANY)
if(WIN32)
    # Use upstream's enabled source set and run-time CPU dispatch tables.
    execute_process(COMMAND "${make}" target=libs --eval
        "sources: ; @$(file >sources.txt,$(sort $(CODEC_SRCS)))echo Selected libvpx sources"
        sources vp9_rtcd.h vpx_scale_rtcd.h vpx_dsp_rtcd.h ${assembly}
        WORKING_DIRECTORY "${work}" COMMAND_ERROR_IS_FATAL ANY)
    file(READ "${work}/sources.txt" sources)
    separate_arguments(sources UNIX_COMMAND "${sources}")
    add_library(vpx STATIC "${work}/vpx_config.c")
    target_compile_definitions(vpx PRIVATE _CRT_SECURE_NO_WARNINGS)
    target_compile_options(vpx PRIVATE /Gy /Gw /utf-8)
    target_include_directories(vpx PRIVATE "${work}" "${vpx_src}")
    foreach(source IN LISTS sources)
        if(source MATCHES "/.+\\.c$")
            target_sources(vpx PRIVATE "${vpx_src}/${source}")
            if(source MATCHES "_avx2\\.c$")
                set_source_files_properties("${vpx_src}/${source}" PROPERTIES COMPILE_OPTIONS /arch:AVX2)
            endif()
        elseif(source MATCHES "\\.asm$" AND NOT source MATCHES "x86_abi_support")
            get_filename_component(name "${source}" NAME_WE)
            set(obj "${work}/${name}.obj")
            add_custom_command(OUTPUT "${obj}" COMMAND "${nasm}/nasm.exe" -f win64
                "-I${work}/" "-I${vpx_src}/" -o "${obj}" "${vpx_src}/${source}"
                DEPENDS "${vpx_src}/${source}" "${work}/vpx_config.asm" VERBATIM)
            target_sources(vpx PRIVATE "${obj}")
        endif()
    endforeach()
else()
    add_custom_command(OUTPUT "${CMAKE_ARCHIVE_OUTPUT_DIRECTORY}/libvpx.a"
        COMMAND "${make}" -j2 libvpx.a
        COMMAND "${CMAKE_COMMAND}" -E copy libvpx.a "${CMAKE_ARCHIVE_OUTPUT_DIRECTORY}/libvpx.a"
        DEPENDS "${work}/vpx_config.h" WORKING_DIRECTORY "${work}" VERBATIM)
    add_custom_target(vpx DEPENDS "${CMAKE_ARCHIVE_OUTPUT_DIRECTORY}/libvpx.a")
    add_dependencies(vpx opus)
endif()
add_custom_target(codecs ALL DEPENDS vpx opus)
file(READ "${vpx_src}/LICENSE" vpx_license)
file(READ "${vpx_src}/PATENTS" patents)
file(READ "${opus_src}/COPYING" opus_license)
file(CONFIGURE OUTPUT "${CMAKE_BINARY_DIR}/RitsukageMedia.LICENSE"
    CONTENT "libvpx\n@vpx_license@\n@patents@\nOpus\n@opus_license@" @ONLY)
