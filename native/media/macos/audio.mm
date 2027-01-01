#include "media.h"

namespace media {
using Stereo = std::array<float, 2>;

class AudioTrack {
    AVAssetReader* reader;
    AVAssetReaderAudioMixOutput* output;
    std::vector<float> samples;
    const float gain;
    int64_t start = 0;
    bool ended = false;

public:
    AudioTrack(AVAsset* asset, AVAssetTrack* track, int64_t from, int64_t to, float volume)
        : gain(volume) {
        NSDictionary* settings = @{
            AVFormatIDKey: @(kAudioFormatLinearPCM), AVSampleRateKey: @(rate),
            AVNumberOfChannelsKey: @2, AVLinearPCMIsFloatKey: @YES,
            AVLinearPCMBitDepthKey: @32, AVLinearPCMIsBigEndianKey: @NO,
            AVLinearPCMIsNonInterleaved: @NO
        };
        output = [[AVAssetReaderAudioMixOutput alloc] initWithAudioTracks:@[track] audioSettings:settings];
        reader = startReader(asset, output, from, to);
    }

    ~AudioTrack() { [reader cancelReading]; }

    bool load() {
        Owned<CMSampleBufferRef> block;
        block.reset([output copyNextSampleBuffer]);
        if (!block.value) {
            require(reader.status != AVAssetReaderStatusFailed);
            ended = true;
            return false;
        }
        const auto* format = CMAudioFormatDescriptionGetStreamBasicDescription(
            CMSampleBufferGetFormatDescription(block.value));
        require(format && format->mSampleRate == rate && format->mChannelsPerFrame == 2 &&
            format->mBytesPerFrame == 2 * sizeof(float) && (format->mFormatFlags & kAudioFormatFlagIsFloat));
        auto data = CMSampleBufferGetDataBuffer(block.value);
        require(data != nullptr);
        const size_t bytes = CMBlockBufferGetDataLength(data);
        require(bytes && bytes % (2 * sizeof(float)) == 0);
        samples.resize(bytes / sizeof(float));
        require(CMBlockBufferCopyDataBytes(data, 0, bytes, samples.data()) == noErr);
        start = rescale(CMSampleBufferGetPresentationTimeStamp(block.value), rate);
        return true;
    }

    void add(int64_t frame, Stereo& mix) {
        if (ended) return;
        while (samples.empty() || frame >= start + int64_t(samples.size() / 2))
            if (!load()) return;
        if (frame < start) return;
        const size_t offset = size_t(frame - start) * 2;
        mix[0] += gain * samples[offset];
        mix[1] += gain * samples[offset + 1];
    }
};

// Preserve track ordinals. If the platform cannot decode a stream, reject the
// source at open time so a later export cannot silently omit part of the mix.
int audioTrackCount(AVAsset* asset, int64_t duration) {
    NSArray<AVAssetTrack*>* tracks = [asset tracksWithMediaType:AVMediaTypeAudio];
    for (AVAssetTrack* track in tracks) {
        AudioTrack probe(asset, track, 0, duration, 1.f);
        require(probe.load());
    }
    return int(tracks.count);
}

class AudioReader {
    std::vector<std::unique_ptr<AudioTrack>> tracks;
    const int64_t start, end;
    const double speed;
    int64_t written = 0;
    int64_t cursor = -1;
    Stereo first{}, next{};

    Stereo mix(int64_t frame) {
        Stereo result{};
        if (frame < end)
            for (const auto& track : tracks) track->add(frame, result);
        return result;
    }

public:
    AudioReader(const char* path, int64_t from, int64_t to, double playbackRate, const float* gains, int count)
        : start(from * (rate / 1000)), end(to * (rate / 1000)), speed(playbackRate) {
        AVAsset* asset = openAsset(path);
        NSArray<AVAssetTrack*>* sources = [asset tracksWithMediaType:AVMediaTypeAudio];
        require(NSUInteger(count) == sources.count, invalid);
        for (int i = 0; i < count; ++i) {
            if (gains[i] != 0.f)
                tracks.push_back(std::make_unique<AudioTrack>(asset, sources[i], from, to, gains[i]));
        }
    }

    int read(float* stereo, int capacity) {
        int count = 0;
        while (count < capacity) {
            const double position = written * speed;
            if (position >= end - start) break;
            const auto offset = int64_t(position);
            const int64_t target = start + offset;
            if (target != cursor) {
                first = (cursor >= 0 && cursor + 1 == target) ? next : mix(target);
                next = mix(target + 1);
                cursor = target;
            }
            const auto fraction = float(position - offset);
            for (int channel = 0; channel < 2; ++channel)
                *stereo++ = std::clamp(first[channel] + fraction * (next[channel] - first[channel]), -1.f, 1.f);
            ++count;
            ++written;
        }
        return count;
    }
};
}

RG_API int rg_audio_open(const char* path, int64_t start, int64_t end, double speed, const float* gains,
    int tracks, media::AudioReader** handle) noexcept {
    if (!handle) return media::invalid;
    *handle = nullptr;
    if (start < 0 || end <= start || !(speed > 0) || !std::isfinite(speed) || !gains || tracks <= 0)
        return media::invalid;
    return media::invoke([&] { *handle = new media::AudioReader(path, start, end, speed, gains, tracks); });
}

RG_API int rg_audio_read(media::AudioReader* reader, float* stereo, int capacity, int* frames) noexcept {
    if (!stereo || capacity < 0 || !frames) return media::invalid;
    return media::invoke([&] { *frames = reader->read(stereo, capacity); });
}

RG_API void rg_audio_close(media::AudioReader* reader) noexcept {
    @autoreleasepool { delete reader; }
}
