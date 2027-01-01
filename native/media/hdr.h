#pragma once

inline float encodePq(float scRgb) {
    // The positive half-float codes form a convenient logarithmic lookup table.
    static const auto table = [] {
        std::array<float, 0x5800> values{};
        for (uint16_t i = 0; i < values.size(); ++i) {
            double p = std::pow(std::min(1.0, XMConvertHalfToFloat(i) / 125.), 2610./16384.);
            values[i] = float(std::pow((3424.+2413.*32.*p)/(4096.+2392.*32.*p), 2523./32.));
        }
        return values;
    }();
    return table[XMConvertFloatToHalf(std::max(0.f, std::min(scRgb, 125.f)))];
}

inline void toP010(const uint16_t* pixels, int w, int h, uint16_t* dest, int yStride = 0, uint16_t* uv = nullptr, int uvStride = 0) {
    int pitch = yStride ? yStride : ((w + 1) & ~1);
    if (!uv) uv = dest + pitch * ((h + 1) & ~1);
    if (!uvStride) uvStride = pitch;
    for (int y = 0; y < h; y += 2) {
        for (int x = 0; x < w; x += 2) {
            float cb = 0.f, cr = 0.f;
            for (int i = 0; i < 4; ++i) {
                auto p = pixels + 4 * (std::min(y+i/2,h-1)*w + std::min(x+i%2,w-1));
                float r = XMConvertHalfToFloat(p[0]);
                float g = XMConvertHalfToFloat(p[1]);
                float b = XMConvertHalfToFloat(p[2]);
                float red = encodePq(.627404f*r + .329283f*g + .043313f*b);
                float green = encodePq(.069097f*r + .919540f*g + .011362f*b);
                float blue = encodePq(.016391f*r + .088013f*g + .895595f*b);
                float luma = .2627f*red + .6780f*green + .0593f*blue;
                dest[x+i%2+(i/2)*pitch] = uint16_t(int(64.5f + 876.f*luma) << 6);
                cb += (blue-luma) / 1.8814f;
                cr += (red-luma) / 1.4746f;
            }
            uv[x] = uint16_t(int(512.5f + 224.f*cb) << 6);
            uv[x+1] = uint16_t(int(512.5f + 224.f*cr) << 6);
        }
        dest += 2*pitch;
        uv += uvStride;
    }
}

inline float decodePq(float code) {
    static const auto table = [] {
        std::array<float, 4096> values{};
        for (int i = 0; i < 4096; ++i) {
            double p = std::pow(i/4095., 32./2523.);
            values[i] = float(125.*std::pow(std::max(0., p-3424./4096.)/(2413./128.-2392./128.*p), 16384./2610.));
        }
        return values;
    }();
    return table[int(std::clamp(code, 0.f, 1.f) * 4095.f + .5f)];
}

inline BYTE srgb(float linear) {
    static const auto table = [] {
        std::array<BYTE, 4096> values{};
        for (int i = 0; i < 4096; ++i) {
            double v = i/4095.;
            values[i] = BYTE(255.*(v <= .0031308 ? 12.92*v : 1.055*std::pow(v,1./2.4)-.055) + .5);
        }
        return values;
    }();
    return table[int(std::clamp(linear, 0.f, 1.f) * 4095.f + .5f)];
}

inline void decodeP010(uint16_t y, const uint16_t* uv, BYTE* bgra, uint16_t* half) {
    float luma = ((y >> 6)-64.f) / 876.f;
    float cb = ((uv[0] >> 6)-512.f) / 896.f;
    float cr = ((uv[1] >> 6)-512.f) / 896.f;
    float r = decodePq(luma + 1.4746f*cr);
    float g = decodePq(luma - .164553f*cb - .571353f*cr);
    float b = decodePq(luma + 1.8814f*cb);
    float red = 1.660491f*r - .587641f*g - .07285f*b;
    float green = -.12455f*r + 1.1329f*g - .00835f*b;
    float blue = -.018151f*r - .100579f*g + 1.11873f*b;
    if (half) {
        half[0] = XMConvertFloatToHalf(red);
        half[1] = XMConvertFloatToHalf(green);
        half[2] = XMConvertFloatToHalf(blue);
        half[3] = 0x3c00;
    }
    if (bgra) {
        float scale = 80.f / 203.f;
        float peak = std::max({red, green, blue}) * scale;
        if (peak > .75f) scale *= (1.f - .0625f/(peak-.5f)) / peak;
        bgra[0] = srgb(blue*scale);
        bgra[1] = srgb(green*scale);
        bgra[2] = srgb(red*scale);
        bgra[3] = 255;
    }
}
