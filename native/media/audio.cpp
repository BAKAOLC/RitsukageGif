#include "media.h"

namespace media {
class AudioTrack {
    Source source;
    float gain;
    int64_t position = 0;
    std::vector<int16_t> block;
    bool done = false;

public:
    AudioTrack(const std::wstring& path, int index, float volume, int64_t start)
        : source(path, index, false), gain(volume / 32768.f) {
        if (start) source.seek(start*10000);
    }

    void mix(float* dest, int64_t start, int frames) {
        const auto end = start + frames;
        while (!done) {
            auto last = position + int64_t(block.size()/2);
            if (start < last && position < end) {
                auto first = std::max(start, position);
                auto data = block.data() + (first-position)*2;
                auto output = dest + (first-start)*2;
                for (int64_t i = 0; i < (std::min(last,end)-first)*2; ++i)
                    output[i] += data[i] * gain;
            }
            if (last >= end) break;
            int64_t time = 0;
            auto sample = source.read(time, MFAudioFormat_PCM);
            if (!sample) {
                done = true;
                break;
            }
            position = std::llround(double(time)*rate / second);
            ComPtr<IMFMediaBuffer> buffer;
            check(sample->ConvertToContiguousBuffer(&buffer));
            BufferLock lock(buffer.Get());
            if (lock.size % 4) throw MF_E_INVALIDMEDIATYPE;
            auto samples = reinterpret_cast<int16_t*>(lock.data);
            block.assign(samples, samples + lock.size/2);
        }
    }
};

// Stereo waveform-similarity overlap-add, 10 ms overlap and 5 ms search.
// Anchor every analysis position to the output clock to avoid audible drift.
class AudioReader {
    static constexpr int hop = rate/100;
    static constexpr int radius = hop/2;

    Runtime runtime;
    std::vector<AudioTrack> tracks;
    const int64_t origin;
    const int64_t length;
    const double speed;
    const int64_t total;
    int64_t produced = 0;
    int64_t windowStart = 0;
    std::vector<float> window;
    std::array<float, hop*2> tail{}, chunk{};
    int offset = hop;

    void mix(float* dest, int64_t start, int frames) {
        std::fill_n(dest, frames*2, 0.f);
        int count = int(std::min<int64_t>(frames, length-start));
        if (count <= 0) return;
        for (auto& track : tracks) track.mix(dest, origin+start, count);
        for (int i = 0; i < count*2; ++i) dest[i] = std::clamp(dest[i],-1.f,1.f);
    }

    int nearest(int center) const {
        int best = center;
        float score = -1.f;
        int limit = int(window.size()/2) - hop*2;
        for (int i = 0; i <= limit; ++i) {
            const auto data = window.data() + i*2;
            float dot = 0, power = 0;
            for (int k = 0; k < hop*2; k += 8) {
                dot += data[k]*tail[k] + data[k+1]*tail[k+1];
                power += data[k]*data[k] + data[k+1]*data[k+1];
            }
            float similarity = dot / std::sqrt(power+1e-9f);
            if (similarity > score || (similarity == score && std::abs(i-center) < std::abs(best-center))) {
                best = i;
                score = similarity;
            }
        }
        return best;
    }

    void stretch() {
        int64_t position = std::llround(double(produced)*speed);
        int64_t start = std::max<int64_t>(position-radius,0);
        int64_t end = position + radius + 2*hop;
        auto retained = std::min<int64_t>(int64_t(window.size()/2),start-windowStart);
        window.erase(window.begin(),window.begin()+retained*2);
        windowStart = start;
        int kept = int(window.size()/2);
        window.resize(size_t(end-start)*2);
        mix(window.data()+kept*2, start+kept, int(end-start)-kept);
        int match = produced == 0 ? 0 : nearest(int(position-start));
        const float* data = window.data() + match*2;
        for (int i = 0; i < hop*2; ++i) {
            float k = produced == 0 ? 1.f : float(i/2)/hop;
            chunk[i] = tail[i] + (data[i]-tail[i])*k;
            tail[i] = data[hop*2+i];
        }
        offset = 0;
    }

public:
    AudioReader(const std::wstring& path, int64_t start, int64_t end, double factor, const float* gains, int count)
        : origin(start*48), length((end-start)*48), speed(factor), total(std::llround(double(length)/speed)) {
        tracks.reserve(count);
        for (int i = 0; i < count; ++i)
            if (gains[i] != 0) tracks.emplace_back(path, i, gains[i], start);
    }

    int read(float* dest, int capacity) {
        int frames = int(std::min<int64_t>(capacity,total-produced));
        if (speed == 1.) {
            mix(dest, produced, frames);
            produced += frames;
        } else {
            for (int i = 0; i < frames;) {
                if (offset == hop) stretch();
                int n = std::min(frames-i, hop-offset);
                std::copy_n(chunk.data()+offset*2,n*2,dest+i*2);
                offset += n;
                produced += n;
                i += n;
            }
        }
        return frames;
    }
};
}

RG_API HRESULT rg_audio_open(const char* path, int64_t start, int64_t end, double speed,
    const float* gains, int tracks, media::AudioReader** reader) noexcept {
    *reader = nullptr;
    if (start < 0 || end <= start || !(speed > 0) || !std::isfinite(speed) || tracks < 1 || !gains)
        return E_INVALIDARG;
    return media::invoke([&] {
        *reader = new media::AudioReader(media::pathFromUtf8(path),start,end,speed,gains,tracks);
    });
}

RG_API HRESULT rg_audio_read(media::AudioReader* reader, float* stereo, int capacity, int* frames) noexcept {
    if (capacity < 0 || !stereo || !frames) return E_INVALIDARG;
    return media::invoke([&] { *frames = reader->read(stereo,capacity); });
}

RG_API void rg_audio_close(media::AudioReader* reader) noexcept { delete reader; }
