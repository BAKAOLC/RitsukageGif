cmake_minimum_required(VERSION 3.21)
project(RitsukageMediaLinux LANGUAGES C)

find_package(PkgConfig REQUIRED)
pkg_check_modules(GST REQUIRED IMPORTED_TARGET
    gstreamer-1.0>=1.18 gstreamer-app-1.0>=1.18 gstreamer-video-1.0>=1.18)

add_library(RitsukageMedia SHARED writer.c reader.c audio.c camera.c mpegts.c)
target_compile_features(RitsukageMedia PRIVATE c_std_11)
target_compile_options(RitsukageMedia PRIVATE -Wall -Wextra)
target_link_libraries(RitsukageMedia PRIVATE PkgConfig::GST m)
set_target_properties(RitsukageMedia PROPERTIES C_VISIBILITY_PRESET hidden)
