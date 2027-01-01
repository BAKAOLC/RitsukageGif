#include "color.h"
#include "../writer.h"
#import <VideoToolbox/VideoToolbox.h>
#include <unistd.h>

namespace media {
static bool supportsMain10() {
    Owned<VTCompressionSessionRef> session;
    NSDictionary* source = @{
        (__bridge NSString*)kCVPixelBufferPixelFormatTypeKey: @(kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange)
    };
    NSDictionary* options = @{
        (__bridge NSString*)kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder: @YES
    };
    if (VTCompressionSessionCreate(nullptr, 1280, 720, kCMVideoCodecType_HEVC, (__bridge CFDictionaryRef)options,
            (__bridge CFDictionaryRef)source, nullptr, nullptr, nullptr, &session.value) != noErr)
        return false;
    bool available = VTSessionSetProperty(session.value, kVTCompressionPropertyKey_ProfileLevel,
                            kVTProfileLevel_HEVC_Main10_AutoLevel) == noErr &&
        VTCompressionSessionPrepareToEncodeFrames(session.value) == noErr;
    VTCompressionSessionInvalidate(session.value);
    return available;
}

static int capabilities() {
    int result = 0;
    Owned<CFArrayRef> encoders;
    if (VTCopyVideoEncoderList(nullptr, &encoders.value) == noErr) {
        bool hevc = false;
        for (NSDictionary* item in (__bridge NSArray*)encoders.value) {
            auto type = [item[(__bridge NSString*)kVTVideoEncoderList_CodecType] unsignedIntValue];
            if (type == kCMVideoCodecType_H264) result |= 1;
            if (type == kCMVideoCodecType_HEVC) hevc = true;
        }
        if (hevc && supportsMain10()) result |= 4;
    }
    AudioFormatID aac = kAudioFormatMPEG4AAC;
    UInt32 bytes = 0;
    if (AudioFormatGetPropertyInfo(kAudioFormatProperty_Encoders, sizeof(aac), &aac, &bytes) == noErr && bytes)
        result |= 2;
    return result;
}

class Writer final : public Output {
    AVAssetWriter* writer;
    AVAssetWriterInput* video;
    AVAssetWriterInputPixelBufferAdaptor* adaptor;
    AVAssetWriterInput* audio[8]{};
    Owned<CMAudioFormatDescriptionRef> pcm;
    int64_t audioFrames[8]{};
    int64_t videoEnd = 0;
    const int width, height, fps, tracks;
    const bool hdr;

    void waitFor(AVAssetWriterInput* input) const {
        for (int retry = 0; retry < 5000; ++retry) {
            require(writer.status == AVAssetWriterStatusWriting);
            if (input.readyForMoreMediaData) return;
            usleep(1000);
        }
        throw failure;
    }

    void addAudio() {
        AudioStreamBasicDescription format{};
        format.mSampleRate = rate;
        format.mFormatID = kAudioFormatLinearPCM;
        format.mFormatFlags = kAudioFormatFlagsNativeFloatPacked;
        format.mBytesPerPacket = format.mBytesPerFrame = 2 * sizeof(float);
        format.mFramesPerPacket = 1;
        format.mChannelsPerFrame = 2;
        format.mBitsPerChannel = 32;
        require(CMAudioFormatDescriptionCreate(nullptr, &format, 0, nullptr, 0, nullptr,
            nullptr, &pcm.value) == noErr);
        NSDictionary* settings = @{
            AVFormatIDKey: @(kAudioFormatMPEG4AAC), AVSampleRateKey: @(rate),
            AVNumberOfChannelsKey: @2, AVEncoderBitRateKey: @160000
        };
        for (int i = 0; i < tracks; ++i) {
            audio[i] = [AVAssetWriterInput assetWriterInputWithMediaType:AVMediaTypeAudio
                outputSettings:settings sourceFormatHint:pcm.value];
            audio[i].expectsMediaDataInRealTime = YES;
            require([writer canAddInput:audio[i]]);
            [writer addInput:audio[i]];
        }
    }

    void fill(CVPixelBufferRef target, const void* data) const {
        PixelLock lock(target, 0);
        if (hdr) {
            auto* y = static_cast<uint16_t*>(CVPixelBufferGetBaseAddressOfPlane(target, 0));
            auto* uv = static_cast<uint16_t*>(CVPixelBufferGetBaseAddressOfPlane(target, 1));
            toP010(static_cast<const uint16_t*>(data), width, height, y,
                int(CVPixelBufferGetBytesPerRowOfPlane(target, 0) / 2), uv,
                int(CVPixelBufferGetBytesPerRowOfPlane(target, 1) / 2));
            CVBufferSetAttachment(target, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_2020,
                kCVAttachmentMode_ShouldPropagate);
            CVBufferSetAttachment(target, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ,
                kCVAttachmentMode_ShouldPropagate);
            CVBufferSetAttachment(target, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_2020,
                kCVAttachmentMode_ShouldPropagate);
            return;
        }
        auto* dst = static_cast<uint8_t*>(CVPixelBufferGetBaseAddress(target));
        auto* src = static_cast<const uint8_t*>(data);
        const size_t row = size_t(width) * 4;
        const size_t stride = CVPixelBufferGetBytesPerRow(target);
        if (!(width & 1) && stride == row) {
            std::memcpy(dst, src, row * height);
            dst += row * height;
        } else {
            for (int y = 0; y < height; ++y, dst += stride, src += row) {
                std::memcpy(dst, src, row);
                if (width & 1) std::memcpy(dst + row, dst + row - 4, 4);
            }
        }
        if (height & 1) std::memcpy(dst, dst - stride, row + (width & 1) * 4);
    }

public:
    Writer(const char* path, int w, int h, int frequency, int quality, bool highRange, int count)
        : width(w), height(h), fps(frequency), tracks(count), hdr(highRange) {
        const int pitch = (width + 1) & ~1, lines = (height + 1) & ~1;
        const int64_t bitrate = int64_t(pitch) * lines * fps * (1875 + quality * quality) / 60000;
        writer = [AVAssetWriter assetWriterWithURL:fileUrl(path) fileType:AVFileTypeMPEG4 error:nullptr];
        require(writer != nil);
        NSMutableDictionary* compression = [@{
            AVVideoAverageBitRateKey: @(std::clamp<int64_t>(bitrate, 250000, 70000000)),
            AVVideoExpectedSourceFrameRateKey: @(fps),
            AVVideoMaxKeyFrameIntervalKey: @(fps * 2),
            AVVideoAllowFrameReorderingKey: @NO
        } mutableCopy];
        if (hdr)
            compression[AVVideoProfileLevelKey] = (__bridge NSString*)kVTProfileLevel_HEVC_Main10_AutoLevel;
        NSDictionary* settings = @{
            AVVideoCodecKey: (hdr ? AVVideoCodecTypeHEVC : AVVideoCodecTypeH264),
            AVVideoWidthKey: @(pitch), AVVideoHeightKey: @(lines),
            AVVideoEncoderSpecificationKey: @{
                (__bridge NSString*)kVTVideoEncoderSpecification_EnableHardwareAcceleratedVideoEncoder: @YES
            },
            AVVideoColorPropertiesKey: @{
                AVVideoColorPrimariesKey: (hdr ? AVVideoColorPrimaries_ITU_R_2020 : AVVideoColorPrimaries_ITU_R_709_2),
                AVVideoTransferFunctionKey: (hdr ? AVVideoTransferFunction_SMPTE_ST_2084_PQ : AVVideoTransferFunction_ITU_R_709_2),
                AVVideoYCbCrMatrixKey: (hdr ? AVVideoYCbCrMatrix_ITU_R_2020 : AVVideoYCbCrMatrix_ITU_R_709_2)
            },
            AVVideoCompressionPropertiesKey: compression
        };
        require([writer canApplyOutputSettings:settings forMediaType:AVMediaTypeVideo]);
        video = [AVAssetWriterInput assetWriterInputWithMediaType:AVMediaTypeVideo outputSettings:settings];
        video.expectsMediaDataInRealTime = YES;
        video.mediaTimeScale = fps * 1000;
        OSType type = hdr ? kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange : kCVPixelFormatType_32BGRA;
        NSDictionary* attrs = @{
            (__bridge NSString*)kCVPixelBufferPixelFormatTypeKey: @(type),
            (__bridge NSString*)kCVPixelBufferWidthKey: @(pitch),
            (__bridge NSString*)kCVPixelBufferHeightKey: @(lines),
            (__bridge NSString*)kCVPixelBufferIOSurfacePropertiesKey: @{}
        };
        adaptor = [[AVAssetWriterInputPixelBufferAdaptor alloc]
            initWithAssetWriterInput:video sourcePixelBufferAttributes:attrs];
        require([writer canAddInput:video]);
        [writer addInput:video];
        if (tracks) addAudio();
        require([writer startWriting]);
        [writer startSessionAtSourceTime:kCMTimeZero];
    }

    ~Writer() override {
        if (writer.status == AVAssetWriterStatusWriting) [writer cancelWriting];
    }

    void writeVideo(const void* data, int bytes, int64_t index) override {
        require(data && bytes >= width * height * (hdr ? 8 : 4) && index >= videoEnd, invalid);
        waitFor(video);
        Owned<CVPixelBufferRef> pixel;
        auto pool = adaptor.pixelBufferPool;
        require(pool && CVPixelBufferPoolCreatePixelBuffer(nullptr, pool, &pixel.value) == kCVReturnSuccess);
        fill(pixel.value, data);
        require([adaptor appendPixelBuffer:pixel.value withPresentationTime:CMTimeMake(index, fps)]);
        videoEnd = index + 1;
    }

    void writeAudio(int track, const float* stereo, int samples) override {
        require(track >= 0 && track < tracks && stereo && samples > 0 && !(samples & 1), invalid);
        waitFor(audio[track]);
        const size_t bytes = size_t(samples) * sizeof(float);
        Owned<CMBlockBufferRef> block;
        require(CMBlockBufferCreateWithMemoryBlock(nullptr, nullptr, bytes, nullptr, nullptr, 0, bytes,
            kCMBlockBufferAssureMemoryNowFlag, &block.value) == noErr);
        require(CMBlockBufferReplaceDataBytes(stereo, block.value, 0, bytes) == noErr);
        Owned<CMSampleBufferRef> sample;
        CMSampleTimingInfo timing = {CMTimeMake(1, rate), CMTimeMake(audioFrames[track], rate), kCMTimeInvalid};
        size_t size = 2 * sizeof(float);
        require(CMSampleBufferCreateReady(nullptr, block.value, pcm.value, samples / 2, 1, &timing,
            1, &size, &sample.value) == noErr);
        require([audio[track] appendSampleBuffer:sample.value]);
        audioFrames[track] += samples / 2;
    }

    void finish() override {
        require(videoEnd && writer.status == AVAssetWriterStatusWriting);
        for (int i = 0; i < tracks; ++i) require(audioFrames[i] > 0);
        [writer endSessionAtSourceTime:CMTimeMake(videoEnd, fps)];
        [video markAsFinished];
        for (int i = 0; i < tracks; ++i) [audio[i] markAsFinished];
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        [writer finishWritingWithCompletionHandler:^{ dispatch_semaphore_signal(done); }];
        require(dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 30 * NSEC_PER_SEC)) == 0);
        require(writer.status == AVAssetWriterStatusCompleted);
    }
};
}

RG_API int rg_capabilities() noexcept {
    static const int flags = [] {
        int value = 0;
        media::invoke([&] { value = media::capabilities(); });
        return value;
    }();
    return flags | media::webmFlags;
}

RG_API int rg_writer_open(const char* path, int w, int h, int fps, int quality, int hdr, int tracks,
    media::Output** handle) noexcept {
    if (!handle) return media::invalid;
    *handle = nullptr;
    if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || int64_t(w) * h > INT32_MAX / (hdr ? 8 : 4)
        || fps <= 0 || fps > 100 || quality < 0 || quality > 100 || tracks < 0 || tracks > 8)
        return media::invalid;
    return media::invoke([&] {
        if (media::isWebM(path)) {
#ifdef RG_WEBM
            if (!hdr) {
                *handle = media::openWebM(path,w,h,fps,quality,tracks);
                return;
            }
#endif
            throw media::invalid;
        }
        *handle = new media::Writer(path, w, h, fps, quality, hdr != 0, tracks);
    });
}

RG_API int rg_writer_video(media::Output* writer, const void* data, int bytes, int64_t index) noexcept {
    return media::invoke([&] { writer->writeVideo(data, bytes, index); });
}

RG_API int rg_writer_audio(media::Output* writer, int track, const float* stereo, int samples) noexcept {
    return media::invoke([&] { writer->writeAudio(track, stereo, samples); });
}

RG_API int rg_writer_finish(media::Output* writer) noexcept {
    return media::invoke([&] { writer->finish(); });
}

RG_API void rg_writer_close(media::Output* writer) noexcept {
    @autoreleasepool { delete writer; }
}
