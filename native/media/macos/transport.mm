#include "media.h"
#include "transport.h"

#import <VideoToolbox/VideoToolbox.h>

namespace media::ts {
class Decoder {
    struct Picture {
        Owned<CVPixelBufferRef> image;
        OSStatus status = noErr;
        int64_t pts = 0;
    };

    void* context;
    Publish publish;
    Owned<CMVideoFormatDescriptionRef> format;
    Owned<VTDecompressionSessionRef> session;
    Owned<VTPixelTransferSessionRef> transfer;
    std::vector<uint8_t> pixels;
    Owned<CVPixelBufferRef> output;
    std::array<Picture, 16> pending;
    size_t buffered = 0;
    bool published = false;

    static void decoded(void*, void* ref, OSStatus status, VTDecodeInfoFlags,
            CVImageBufferRef image, CMTime, CMTime) {
        auto* picture = static_cast<Picture*>(ref);
        picture->status = status;
        if (image) picture->image.reset(CVPixelBufferRetain(image));
    }

    void configure(const Frame& frame) {
        drain();
        if (session.value) {
            VTDecompressionSessionInvalidate(session.value);
            session.reset();
        }
        format.reset();
        if (frame.codec == mpeg2) {
            require(CMVideoFormatDescriptionCreate(nullptr, kCMVideoCodecType_MPEG2Video, frame.width,
                frame.height, nullptr, &format.value) == noErr);
        } else {
            const uint8_t* units[] = {frame.vps.data(), frame.sps.data(), frame.pps.data()};
            const size_t sizes[] = {frame.vps.size(), frame.sps.size(), frame.pps.size()};
            if (frame.codec == avc)
                require(CMVideoFormatDescriptionCreateFromH264ParameterSets(nullptr, 2, units + 1,
                    sizes + 1, 4, &format.value) == noErr);
            else
                require(CMVideoFormatDescriptionCreateFromHEVCParameterSets(nullptr, 3, units,
                    sizes, 4, nullptr, &format.value) == noErr);
        }
        auto dimensions = CMVideoFormatDescriptionGetDimensions(format.value);
        require(dimensions.width > 0 && dimensions.height > 0 &&
            int64_t(dimensions.width) * dimensions.height <= 64 * 1024 * 1024, invalid);
        VTDecompressionOutputCallbackRecord callback{decoded, nullptr};
        require(VTDecompressionSessionCreate(nullptr, format.value, nullptr, nullptr,
            &callback, &session.value) == noErr);
    }

    Picture* earliest() {
        Picture* first = nullptr;
        for (auto& picture : pending)
            if (picture.image.value && (!first || picture.pts < first->pts)) first = &picture;
        return first;
    }

    void present(Picture& picture) {
        require(VTPixelTransferSessionTransferImage(transfer.value, picture.image.value, output.value) == noErr);
        buffered -= CVPixelBufferGetDataSize(picture.image.value);
        picture.image.reset();
        PixelLock lock(output.value, kCVPixelBufferLock_ReadOnly);
        require(publish(context, pixels.data(), double(picture.pts) / 90000) == 0);
        published = true;
    }

    void drain() {
        while (auto* first = earliest()) present(*first);
    }

    Picture* nextSlot() {
        for (auto& picture : pending)
            if (!picture.image.value) return &picture;
        auto* first = earliest();
        present(*first);
        return first;
    }

public:
    Decoder(int width, int height, void* context, Publish publish)
        : context(context), publish(publish), pixels(size_t(width) * height * 4) {
        require(CVPixelBufferCreateWithBytes(nullptr, width, height, kCVPixelFormatType_32BGRA,
            pixels.data(), size_t(width) * 4, nullptr, nullptr, nullptr, &output.value) == kCVReturnSuccess);
        require(VTPixelTransferSessionCreate(nullptr, &transfer.value) == noErr);
    }

    ~Decoder() {
        if (session.value) VTDecompressionSessionInvalidate(session.value);
        if (transfer.value) VTPixelTransferSessionInvalidate(transfer.value);
    }

    void submit(const Frame& frame) {
        if (frame.changed) configure(frame);
        Owned<CMBlockBufferRef> data;
        Owned<CMSampleBufferRef> sample;
        const auto size = frame.data.size();
        require(CMBlockBufferCreateWithMemoryBlock(nullptr, nullptr, size, nullptr, nullptr,
            0, size, 0, &data.value) == noErr);
        require(CMBlockBufferReplaceDataBytes(frame.data.data(), data.value, 0, size) == noErr);
        CMSampleTimingInfo timing{kCMTimeInvalid, CMTimeMake(frame.pts, 90000), CMTimeMake(frame.dts, 90000)};
        require(CMSampleBufferCreateReady(nullptr, data.value, format.value, 1, 1, &timing, 1,
            &size, &sample.value) == noErr);

        // No async or temporal flags. VideoToolbox calls back before DecodeFrame returns.
        auto* slot = nextSlot();
        slot->pts = frame.pts;
        slot->status = noErr;
        require(VTDecompressionSessionDecodeFrame(session.value, sample.value,
            VTDecodeFrameFlags(0), slot, nullptr) == noErr);
        require(slot->status == noErr);
        if (slot->image.value) buffered += CVPixelBufferGetDataSize(slot->image.value);

        // Keep decoder-native buffers only until their presentation time passes
        // the decode clock. Convert and scale straight into the shared BGRA frame.
        while (auto* first = earliest()) {
            if (buffered <= 128 * 1024 * 1024 && first->pts > frame.dts) break;
            present(*first);
        }
    }

    void finish() {
        drain();
        require(published);
    }
};
}

RG_API int rg_ts_available() noexcept { return 1; }

RG_API int rg_ts_decode(int width, int height, void* context, media::ts::ReadBytes read,
        media::ts::Publish publish) noexcept {
    if (!read || !publish || width <= 0 || height <= 0 || int64_t(width) * height > 16 * 1024 * 1024)
        return media::invalid;
    return media::invoke([&] {
        media::ts::Decoder decoder(width, height, context, publish);
        media::ts::Demuxer<media::ts::Decoder> stream(decoder);
        stream.run(context, read);
        decoder.finish();
    });
}
