#pragma once

#include <cstdint>
#include <string_view>

namespace media {
struct Output {
    virtual ~Output() = default;
    virtual void writeVideo(const void* data, int bytes, int64_t index) = 0;
    virtual void writeAudio(int track, const float* stereo, int samples) = 0;
    virtual void finish() = 0;
};

inline bool isWebM(std::string_view path) {
    if (path.size() < 5) return false;
    auto suffix = path.substr(path.size()-5);
    return suffix[0] == '.' && (suffix[1]|32) == 'w' && (suffix[2]|32) == 'e'
        && (suffix[3]|32) == 'b' && (suffix[4]|32) == 'm';
}

#ifdef RG_WEBM
constexpr int webmFlags = 8 | 16; // VP9 and Opus
Output* openWebM(const char* path, int w, int h, int fps, int quality, int tracks);
#else
constexpr int webmFlags = 0;
#endif
}
