#pragma once
#include "media.h"

namespace media {
using BYTE = uint8_t;

inline float XMConvertHalfToFloat(uint16_t bits) {
    __fp16 value;
    std::memcpy(&value, &bits, sizeof(value));
    return value;
}

inline uint16_t XMConvertFloatToHalf(float value) {
    __fp16 halfValue = static_cast<__fp16>(value);
    uint16_t bits;
    std::memcpy(&bits, &halfValue, sizeof(bits));
    return bits;
}
#include "../hdr.h"
}
