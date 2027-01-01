#pragma once

#import <AVFoundation/AVFoundation.h>
#import <AVFAudio/AVFAudio.h>
#import <AudioToolbox/AudioToolbox.h>
#import <CoreMedia/CoreMedia.h>
#import <CoreVideo/CoreVideo.h>
#import <dispatch/dispatch.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <vector>

#define RG_API extern "C" __attribute__((visibility("default")))

namespace media {
constexpr int rate = 48'000;
constexpr int invalid = -2147024809; // E_INVALIDARG
constexpr int failure = -2147467259; // E_FAIL

inline void require(bool valid, int error = failure) {
    if (!valid) throw error;
}

// Calls enter from managed workers, which have no autorelease pool.
template<class Function>
int invoke(Function action) noexcept {
    @autoreleasepool {
        try {
            action();
            return 0;
        } catch (int error) {
            return error;
        } catch (...) {
            return failure;
        }
    }
}

template<class T>
struct Owned {
    T value = nullptr;

    Owned() = default;
    Owned(const Owned&) = delete;
    Owned& operator=(const Owned&) = delete;
    ~Owned() { reset(); }

    void reset(T next = nullptr) {
        if (value) CFRelease(value);
        value = next;
    }
};

struct PixelLock {
    CVPixelBufferRef buffer;
    CVPixelBufferLockFlags flags;

    PixelLock(CVPixelBufferRef image, CVPixelBufferLockFlags access) : buffer(image), flags(access) {
        require(CVPixelBufferLockBaseAddress(buffer, flags) == kCVReturnSuccess);
    }
    ~PixelLock() { CVPixelBufferUnlockBaseAddress(buffer, flags); }
};

inline NSURL* fileUrl(const char* path) {
    require(path && *path, invalid);
    return [NSURL fileURLWithFileSystemRepresentation:path isDirectory:NO relativeToURL:nil];
}

inline AVURLAsset* openAsset(const char* path) {
    return [AVURLAsset URLAssetWithURL:fileUrl(path) options:@{AVURLAssetPreferPreciseDurationAndTimingKey: @YES}];
}

inline int64_t rescale(CMTime time, int scale) {
    require(CMTIME_IS_NUMERIC(time));
    return CMTimeConvertScale(time, scale, kCMTimeRoundingMethod_Default).value;
}

inline AVAssetReader* startReader(AVAsset* asset, AVAssetReaderOutput* output, int64_t startMs, int64_t endMs) {
    AVAssetReader* reader = [[AVAssetReader alloc] initWithAsset:asset error:nullptr];
    output.alwaysCopiesSampleData = NO;
    require(reader && [reader canAddOutput:output]);
    [reader addOutput:output];
    reader.timeRange = CMTimeRangeFromTimeToTime(CMTimeMake(startMs, 1000), CMTimeMake(endMs, 1000));
    require([reader startReading]);
    return reader;
}

int audioTrackCount(AVAsset* asset, int64_t duration);
}
