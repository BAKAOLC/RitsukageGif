#pragma once
#include <algorithm>
#include <cstdint>
#if defined(_M_X64)
#include <immintrin.h>
#endif

namespace media {
using BYTE = uint8_t;
#if defined(_M_X64)
// Average the 2x2 RGB footprints before the chroma dot products. The two
// green terms in Y keep both signed intermediate products below 32768.
inline void nv12Block(const BYTE* top, const BYTE* bottom, BYTE* luma0, BYTE* luma1, BYTE* chroma) {
    const auto green = _mm_setr_epi8(0,1,2,1,4,5,6,5,8,9,10,9,12,13,14,13);
    const auto yWeights = _mm_set1_epi32(0x4e2f4f10);
    const auto uWeights = _mm_set1_epi32(0x00e6aa70);
    const auto vWeights = _mm_set1_epi32(0x00709af6);
    const auto mask = _mm_set1_epi16(255);
    auto row = [=](const BYTE* src, BYTE* dest) {
        auto left = _mm_loadu_si128(reinterpret_cast<const __m128i*>(src));
        auto right = _mm_loadu_si128(reinterpret_cast<const __m128i*>(src + 16));
        auto a = _mm_maddubs_epi16(_mm_shuffle_epi8(left, green), yWeights);
        auto b = _mm_maddubs_epi16(_mm_shuffle_epi8(right, green), yWeights);
        auto y = _mm_srli_epi16(_mm_add_epi16(_mm_hadd_epi16(a,b), _mm_set1_epi16(4224)), 8);
        _mm_storel_epi64(reinterpret_cast<__m128i*>(dest), _mm_packus_epi16(y,y));
        return std::pair{left, right};
    };
    auto a = row(top, luma0);
    auto b = row(bottom, luma1);
    auto sums = [=](__m128i p, __m128i q) {
        auto rb = _mm_add_epi16(_mm_and_si128(p,mask), _mm_and_si128(q,mask));
        auto ga = _mm_add_epi16(_mm_srli_epi16(p,8), _mm_srli_epi16(q,8));
        return std::pair{rb, ga};
    };
    auto c = sums(a.first, b.first);
    auto d = sums(a.second, b.second);
    auto average = [](__m128i p, __m128i q) {
        return _mm_srli_epi16(_mm_add_epi16(_mm_hadd_epi32(p,q), _mm_set1_epi16(2)), 2);
    };
    auto colors = _mm_or_si128(average(c.first, d.first), _mm_slli_epi16(average(c.second, d.second), 8));
    auto uv = _mm_hadd_epi16(_mm_maddubs_epi16(colors,uWeights), _mm_maddubs_epi16(colors,vWeights));
    uv = _mm_add_epi16(uv, _mm_set1_epi16(-32640));
    auto packed = _mm_shuffle_epi8(uv, _mm_setr_epi8(1,9,3,11,5,13,7,15,-1,-1,-1,-1,-1,-1,-1,-1));
    _mm_storel_epi64(reinterpret_cast<__m128i*>(chroma), packed);
}
#endif

inline void toNv12(const BYTE* pixels, int w, int h, BYTE* dest) {
    int pitch = (w + 1) & ~1;
    BYTE* uv = dest + pitch * ((h + 1) & ~1);
#if defined(_M_X64)
    static const bool vectorized = IsProcessorFeaturePresent(PF_SSSE3_INSTRUCTIONS_AVAILABLE) != 0;
#endif
    for (int y = 0; y < h; y += 2) {
        auto row0 = pixels + y * w * 4;
        auto row1 = y + 1 < h ? row0 + w * 4 : row0;
        int x = 0;
#if defined(_M_X64)
        if (vectorized) {
            for (; x + 8 <= w; x += 8)
                nv12Block(row0 + 4*x, row1 + 4*x, dest + x, dest + pitch + x, uv + x);
        }
#endif
        for (; x < w; x += 2) {
            int r = 0, g = 0, b = 0;
            for (int i = 0; i < 4; ++i) {
                auto p = (i < 2 ? row0 : row1) + std::min(x + i%2, w-1) * 4;
                r += p[2];
                g += p[1];
                b += p[0];
                dest[x + i%2 + (i/2)*pitch] = BYTE((47*p[2] + 157*p[1] + 16*p[0] + 4224) >> 8);
            }
            r = (r + 2) >> 2;
            g = (g + 2) >> 2;
            b = (b + 2) >> 2;
            uv[x] = BYTE((-26*r - 86*g + 112*b + 32896) >> 8);
            uv[x+1] = BYTE((112*r - 102*g - 10*b + 32896) >> 8);
        }
        dest += 2 * pitch;
        uv += pitch;
    }
}
}
