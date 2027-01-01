#include "color.h"

namespace media {
static CGRect displayBounds(AVAssetTrack* track) {
    CGRect bounds = {CGPointZero, track.naturalSize};
    return CGRectApplyAffineTransform(bounds, track.preferredTransform);
}

class Reader {
    AVURLAsset* asset;
    AVAssetTrack* track;
    AVAssetReader* reader;
    AVAssetReaderTrackOutput* output;
    Owned<CMSampleBufferRef> current, next;
    CGRect display;
    CGAffineTransform inverse;
    OSType pixelType;
    int64_t lastRequest = 0;
    bool exhausted = false;

    void seek(int64_t start) {
        [reader cancelReading];
        current.reset();
        next.reset();
        NSDictionary* settings = @{(__bridge NSString*)kCVPixelBufferPixelFormatTypeKey: @(pixelType)};
        output = [[AVAssetReaderTrackOutput alloc] initWithTrack:track outputSettings:settings];
        reader = startReader(asset, output, start, duration);
        current.reset([output copyNextSampleBuffer]);
        if (!current.value && start > 0) {
            // A long final still can start before the requested time range.
            seek(0);
            return;
        }
        auto pixel = current.value ? CMSampleBufferGetImageBuffer(current.value) : nullptr;
        require(pixel && CVPixelBufferGetPixelFormatType(pixel) == pixelType);
        exhausted = false;
    }

    CVPixelBufferRef frameAt(int64_t ms) {
        ms = std::clamp<int64_t>(ms, 0, duration - 1);
        if (ms < lastRequest || ms > lastRequest + 1000) seek(std::max<int64_t>(0, ms - 250));
        lastRequest = ms;
        while (!exhausted) {
            if (!next.value) next.reset([output copyNextSampleBuffer]);
            if (!next.value) {
                require(reader.status != AVAssetReaderStatusFailed);
                exhausted = true;
                break;
            }
            if (rescale(CMSampleBufferGetPresentationTimeStamp(next.value), 1000) > ms) break;
            std::swap(current.value, next.value);
            next.reset();
        }
        auto pixel = CMSampleBufferGetImageBuffer(current.value);
        require(pixel && CVPixelBufferGetPixelFormatType(pixel) == pixelType);
        return pixel;
    }

public:
    double frameRate() const { return track.nominalFrameRate; }
    int width, height, tracks;
    int64_t duration;
    bool hdr = false;

    explicit Reader(const char* path) : asset(openAsset(path)) {
        track = [asset tracksWithMediaType:AVMediaTypeVideo].firstObject;
        require(track != nil);
        require(CMTIME_IS_NUMERIC(asset.duration));
        duration = CMTimeConvertScale(asset.duration, 1000, kCMTimeRoundingMethod_RoundTowardPositiveInfinity).value;
        display = displayBounds(track);
        inverse = CGAffineTransformInvert(track.preferredTransform);
        width = int(std::lround(display.size.width));
        height = int(std::lround(display.size.height));
        require(width > 0 && width <= 16384 && height > 0 && height <= 16384 && duration > 0);
        for (id item in track.formatDescriptions) {
            auto desc = (__bridge CMFormatDescriptionRef)item;
            auto transfer = CMFormatDescriptionGetExtension(desc, kCMFormatDescriptionExtension_TransferFunction);
            if (transfer && CFEqual(transfer, kCVImageBufferTransferFunction_SMPTE_ST_2084_PQ)) hdr = true;
        }
        pixelType = hdr ? kCVPixelFormatType_420YpCbCr10BiPlanarVideoRange : kCVPixelFormatType_32BGRA;
        seek(0);
        tracks = audioTrackCount(asset, duration);
    }

    ~Reader() { [reader cancelReading]; }

    void render(int64_t ms, int w, int h, uint8_t* bgra, uint16_t* linear) {
        require(w > 0 && h > 0 && (bgra || (hdr && linear)), invalid);
        auto pixel = frameAt(ms);
        PixelLock lock(pixel, kCVPixelBufferLock_ReadOnly);
        const auto srcW = int(CVPixelBufferGetWidth(pixel));
        const auto srcH = int(CVPixelBufferGetHeight(pixel));
        const auto stride = hdr ? CVPixelBufferGetBytesPerRowOfPlane(pixel, 0)
                                : CVPixelBufferGetBytesPerRow(pixel);
        auto* base = static_cast<const uint8_t*>(hdr ? CVPixelBufferGetBaseAddressOfPlane(pixel, 0)
                                                     : CVPixelBufferGetBaseAddress(pixel));
        if (!hdr && srcW == w && srcH == h && CGAffineTransformIsIdentity(inverse)) {
            for (int y = 0; y < h; ++y)
                std::memcpy(bgra + size_t(y) * w * 4, base + y * stride, size_t(w) * 4);
            return;
        }

        auto* uv = hdr ? static_cast<const uint8_t*>(CVPixelBufferGetBaseAddressOfPlane(pixel, 1)) : nullptr;
        const auto uvStride = hdr ? CVPixelBufferGetBytesPerRowOfPlane(pixel, 1) : 0;
        // Map display pixel centres into the decoded image. The track matrix may
        // rotate or mirror phone videos and need not start at the origin.
        const CGSize natural = track.naturalSize;
        const double stepX = display.size.width / w, stepY = display.size.height / h;
        const double sx = srcW / natural.width, sy = srcH / natural.height;
        for (int y = 0; y < h; ++y) {
            const CGPoint point = CGPointApplyAffineTransform(
                CGPointMake(display.origin.x + 0.5 * stepX, display.origin.y + (y + 0.5) * stepY), inverse);
            for (int x = 0; x < w; ++x) {
                const int u = std::clamp(int((point.x + x * stepX * inverse.a) * sx), 0, srcW - 1);
                const int v = std::clamp(int((point.y + x * stepX * inverse.b) * sy), 0, srcH - 1);
                const auto* row = base + v * stride;
                const size_t offset = (size_t(y) * w + x) * 4;
                if (hdr) {
                    const auto* chroma = reinterpret_cast<const uint16_t*>(uv + (v / 2) * uvStride);
                    decodeP010(reinterpret_cast<const uint16_t*>(row)[u], chroma + (u & ~1),
                        bgra ? bgra + offset : nullptr, linear ? linear + offset : nullptr);
                } else {
                    std::memcpy(bgra + offset, row + u * 4, 4);
                }
            }
        }
    }
};
}

RG_API int rg_reader_dimensions(const char* path, int* width, int* height) noexcept {
    return media::invoke([&] {
        AVURLAsset* asset = [AVURLAsset URLAssetWithURL:media::fileUrl(path) options:nil];
        AVAssetTrack* track = [asset tracksWithMediaType:AVMediaTypeVideo].firstObject;
        media::require(track != nil);
        auto display = media::displayBounds(track);
        *width = int(std::lround(display.size.width));
        *height = int(std::lround(display.size.height));
    });
}

RG_API int rg_reader_open(const char* path, media::Reader** handle, int* width, int* height,
    int64_t* duration, int* hdr, int* tracks) noexcept {
    if (!handle || !width || !height || !duration || !hdr || !tracks) return media::invalid;
    *handle = nullptr;
    return media::invoke([&] {
        auto* reader = new media::Reader(path);
        *width = reader->width;
        *height = reader->height;
        *duration = reader->duration;
        *hdr = reader->hdr;
        *tracks = reader->tracks;
        *handle = reader;
    });
}

RG_API int rg_reader_frame(media::Reader* reader, int64_t position, int w, int h,
    uint8_t* bgra, uint16_t* linear) noexcept {
    return media::invoke([&] { reader->render(position, w, h, bgra, linear); });
}

RG_API double rg_reader_fps(media::Reader* reader) noexcept { return reader->frameRate(); }

RG_API void rg_reader_close(media::Reader* reader) noexcept {
    @autoreleasepool { delete reader; }
}
