#pragma once
#include "media.h"
#include <cstring>

namespace media {
inline void copyBgra(IMFSample* sample, BYTE* bgra, int width, int height, LONG stride) {
    auto copyRows = [&](const BYTE* first, LONG pitch) {
        for (int row = 0; row < height; ++row) {
            auto dest = bgra + row*width*4;
            std::memcpy(dest, first + ptrdiff_t(row)*pitch, width*4);
            for (int x = 0; x < width; ++x) dest[x*4 + 3] = 255;
        }
    };
    ComPtr<IMFMediaBuffer> buffer;
    check(sample->ConvertToContiguousBuffer(&buffer));
    ComPtr<IMF2DBuffer> surface;
    if (SUCCEEDED(buffer.As(&surface))) {
        // Lock2D already points at the top row, including for bottom-up DIBs.
        BYTE* first = nullptr;
        LONG pitch = 0;
        check(surface->Lock2D(&first, &pitch));
        copyRows(first, pitch);
        check(surface->Unlock2D());
    } else {
        BufferLock lock(buffer.Get());
        auto pitch = std::abs(int64_t(stride));
        if (pitch < width*4 || lock.size < (height-1)*pitch + width*4) throw MF_E_BUFFERTOOSMALL;
        copyRows(lock.data + (stride < 0 ? (height-1)*pitch : 0), stride);
    }
}
}
