add_library(RitsukageMedia SHARED writer.mm reader.mm audio.mm camera.mm transport.mm)
set_target_properties(RitsukageMedia PROPERTIES
    OBJCXX_STANDARD 17
    OBJCXX_STANDARD_REQUIRED ON)
target_compile_options(RitsukageMedia PRIVATE "$<$<COMPILE_LANGUAGE:OBJCXX>:-fobjc-arc>"
    -fblocks -fvisibility=hidden -Wall -Wextra)
target_link_libraries(RitsukageMedia PRIVATE
    "-framework Foundation"
    "-framework AVFoundation"
    "-framework AVFAudio"
    "-framework AudioToolbox"
    "-framework VideoToolbox"
    "-framework CoreMedia"
    "-framework CoreVideo"
    "-framework CoreGraphics")
