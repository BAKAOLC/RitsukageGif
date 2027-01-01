#include "color.h"
#include <cstring>
#include <propvarutil.h>

namespace media {
static bool displayAperture(IMFMediaType* type, MFVideoArea& area) {
    return SUCCEEDED(type->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<BYTE*>(&area),
        sizeof(area), nullptr));
}

Source::Source(const std::wstring& path, int audioTrack, bool videoProcessing) {
    ComPtr<IMFAttributes> attributes;
    check(MFCreateAttributes(&attributes, 1));
    if (videoProcessing) check(attributes->SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, TRUE));
    check(MFCreateSourceReaderFromURL(path.c_str(), attributes.Get(), &reader));
    std::vector<DWORD> audioStreams;
    bool mpeg4 = false;
    for (DWORD i = 0;; ++i) {
        ComPtr<IMFMediaType> type;
        HRESULT hr = reader->GetNativeMediaType(i, 0, &type);
        if (hr == MF_E_INVALIDSTREAMNUMBER) break;
        check(hr);
        GUID major{};
        check(type->GetGUID(MF_MT_MAJOR_TYPE, &major));
        if (major == MFMediaType_Video && audioTrack < 0 && index == DWORD(MF_SOURCE_READER_INVALID_STREAM_INDEX))
            index = i;
        if (major == MFMediaType_Audio) {
            ++tracks;
            if (audioTrack >= 0) {
                UINT32 bytes = 0;
                if (audioStreams.empty())
                    mpeg4 = SUCCEEDED(type->GetBlobSize(MF_MT_MPEG4_SAMPLE_DESCRIPTION, &bytes));
                audioStreams.push_back(i);
            }
        }
    }
    // The Windows MPEG-4 source enumerates the 'trak' atoms in reverse order.
    // Its stream identifiers are assigned after enumeration, so sorting those
    // identifiers cannot restore the order used by the mixer and the file.
    if (audioTrack >= 0 && audioTrack < tracks)
        index = audioStreams[mpeg4 ? tracks - 1 - audioTrack : audioTrack];
    if (index == DWORD(MF_SOURCE_READER_INVALID_STREAM_INDEX)) throw MF_E_INVALIDSTREAMNUMBER;
    check(reader->SetStreamSelection(DWORD(MF_SOURCE_READER_ALL_STREAMS), FALSE));
    check(reader->SetStreamSelection(index, TRUE));
    if (audioTrack >= 0) check(reader->SetCurrentMediaType(index, nullptr, audioType(false).Get()));
}

void Source::seek(int64_t position) {
    PROPVARIANT value{};
    value.vt = VT_I8;
    value.hVal.QuadPart = position;
    check(reader->SetCurrentPosition(GUID_NULL, value));
}

ComPtr<IMFSample> Source::read(int64_t& time, const GUID& format, uint64_t size) {
    for (;;) {
        DWORD flags = 0;
        ComPtr<IMFSample> sample;
        check(reader->ReadSample(index, 0, nullptr, &flags, &time, &sample));
        if (flags & MF_SOURCE_READERF_ERROR) throw MF_E_INVALID_FILE_FORMAT;
        if (flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) {
            ComPtr<IMFMediaType> type;
            GUID actual{};
            check(reader->GetCurrentMediaType(index, &type));
            check(type->GetGUID(MF_MT_SUBTYPE, &actual));
            if (actual != format) throw MF_E_INVALIDMEDIATYPE;
            if (size) {
                if (MFGetAttributeUINT64(type.Get(), MF_MT_FRAME_SIZE, 0) != size) throw MF_E_INVALIDMEDIATYPE;
            } else if (MFGetAttributeUINT32(type.Get(), MF_MT_AUDIO_BITS_PER_SAMPLE, 0) != 16 ||
                MFGetAttributeUINT32(type.Get(), MF_MT_AUDIO_SAMPLES_PER_SECOND, 0) != rate ||
                MFGetAttributeUINT32(type.Get(), MF_MT_AUDIO_NUM_CHANNELS, 0) != 2) {
                throw MF_E_INVALIDMEDIATYPE;
            }
        }
        if (sample || flags & MF_SOURCE_READERF_ENDOFSTREAM) return sample;
    }
}

// Precompute the source pixel pair and subpixel weight for each viewport
// coordinate. Playback can reuse both maps until the viewport is resized.
struct Filter {
    int first, next, weight;

    template<typename T>
    int blend(T a, T b) const {
        return a * (256-weight) + b * weight;
    }

    static void prepare(std::vector<Filter>& map, int size, int source) {
        if (int(map.size()) == size) return;
        map.resize(size);
        for (int x = 0; x < size; ++x) {
            int center = int((int64_t(2*x+1)*source*128 + size/2)/size) - 128;
            int pos = std::max(center, 0);
            int first = pos >> 8;
            map[x] = {first, std::min(first+1,source-1), pos & 255};
        }
    }
};

class VideoReader {
    Runtime runtime;
    Source stream;
    uint64_t coded{};
    int offsetX = 0, offsetY = 0;
    int stride = 0;
    int64_t duration = 0;
    int64_t frameTime = 0;
    int64_t frameEnd = 0;
    int64_t nominal = 0;
    bool exhausted = false;
    ComPtr<IMFSample> current;
    std::vector<uint16_t> p010;
    std::vector<Filter> columns, rows;

    void advance(int64_t position) {
        // Sequential playback reuses the decoder. Scrubbing backwards must
        // flush the reference frames and restart at the preceding key frame.
        position = std::clamp<int64_t>(position, 0, duration - 1);
        if (position < frameTime || position > frameEnd + second) {
            stream.seek(position);
            current.Reset();
            exhausted = false;
        }
        while (!exhausted && (!current || frameEnd <= position)) {
            int64_t time = 0;
            auto next = stream.read(time, hdr ? MFVideoFormat_P010 : MFVideoFormat_RGB32, coded);
            if (!next) {
                exhausted = true;
                if (!current) throw MF_E_END_OF_STREAM;
                break;
            }
            current = std::move(next);
            int64_t span = 0;
            current->GetSampleDuration(&span);
            frameTime = time;
            frameEnd = time + (span > 0 ? span : nominal);
        }
    }

    void copySdr(const BYTE* first, int pitch, int w, int h, BYTE* bgra) const {
        for (int row = 0; row < h; ++row) {
            BYTE* dest = bgra + row * w * 4;
            if (width == w && height == h) {
                std::memcpy(dest, first+ptrdiff_t(row)*pitch, w*4);
                for (int i = 0; i < w; ++i) dest[i*4+3] = 255;
            } else {
                auto y = rows[row];
                auto top = first + ptrdiff_t(y.first)*pitch;
                auto bottom = first + ptrdiff_t(y.next)*pitch;
                for (int x = 0; x < w; ++x) {
                    auto column = columns[x];
                    for (int c = 0; c < 3; ++c) {
                        int left = column.first*4+c;
                        int right = column.next*4+c;
                        int a = column.blend(top[left], top[right]);
                        int b = column.blend(bottom[left], bottom[right]);
                        dest[x*4+c] = BYTE((y.blend(a,b)+32768) >> 16);
                    }
                    dest[x*4+3] = 255;
                }
            }
        }
    }

    void copyHdr(IMFMediaBuffer* buffer, int w, int h, BYTE* bgra, uint16_t* half) {
        int pitch = int(coded >> 32);
        int lines = int(UINT32(coded));
        ComPtr<IMF2DBuffer> surface;
        p010.resize(size_t(pitch) * lines * 3 / 2);
        if (SUCCEEDED(buffer->QueryInterface(IID_PPV_ARGS(&surface)))) {
            check(surface->ContiguousCopyTo(reinterpret_cast<BYTE*>(p010.data()), DWORD(p010.size()*2)));
        } else {
            BufferLock lock(buffer);
            if (stride < pitch*2 || lock.size < size_t(stride)*lines*3/2) throw MF_E_BUFFERTOOSMALL;
            for (int i = 0; i < lines*3/2; ++i)
                std::memcpy(p010.data() + i*pitch, lock.data + i*stride, pitch*2);
        }
        for (int y = 0; y < h; ++y) {
            bool scaled = w != width || h != height;
            auto row = scaled ? rows[y] : Filter{y,y,0};
            const auto top = p010.data() + (offsetY+row.first)*pitch + offsetX;
            const auto bottom = p010.data() + (offsetY+row.next)*pitch + offsetX;
            int sy = offsetY + (row.weight < 128 ? row.first : row.next);
            const auto uv = p010.data() + (lines+sy/2)*pitch;
            for (int x = 0; x < w; ++x) {
                int sx = x;
                uint16_t luma;
                if (scaled) {
                    auto column = columns[x];
                    int a = column.blend(top[column.first] >> 6, top[column.next] >> 6);
                    int b = column.blend(bottom[column.first] >> 6, bottom[column.next] >> 6);
                    luma = uint16_t(((row.blend(a,b)+32768) >> 16) << 6);
                    sx = column.weight < 128 ? column.first : column.next;
                } else {
                    luma = top[x];
                }
                int dest = (y*w+x)*4;
                decodeP010(luma, uv+((sx+offsetX) & ~1), bgra ? bgra+dest : nullptr, half ? half+dest : nullptr);
            }
        }
    }

public:
    int width = 0, height = 0;
    bool hdr = false;
    int tracks() const { return stream.tracks; }
    double frameRate() const { return static_cast<double>(second) / nominal; }
    int64_t durationMs() const { return (duration + 9999)/10000; }

    explicit VideoReader(const std::wstring& path) : stream(path, -1, true) {
        ComPtr<IMFMediaType> native;
        check(stream.reader->GetNativeMediaType(stream.index, 0, &native));
        hdr = MFGetAttributeUINT32(native.Get(), MF_MT_TRANSFER_FUNCTION, 0) == MFVideoTransFunc_2084;
        // Native P010 preserves both planes and the aperture of padded HEVC sources.
        if (hdr) stream = Source(path, -1, false);
        auto target = mediaType(MFMediaType_Video, hdr ? MFVideoFormat_P010 : MFVideoFormat_RGB32);
        if (hdr) {
            check(target->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT2020));
            check(target->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_2084));
            check(target->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT2020_10));
        }
        check(target->SetUINT64(MF_MT_FRAME_SIZE, MFGetAttributeUINT64(native.Get(), MF_MT_FRAME_SIZE, 0)));
        check(stream.reader->SetCurrentMediaType(stream.index, nullptr, target.Get()));
        ComPtr<IMFMediaType> type;
        check(stream.reader->GetCurrentMediaType(stream.index, &type));
        check(type->GetUINT64(MF_MT_FRAME_SIZE, &coded));
        width = int(coded >> 32);
        height = int(UINT32(coded));
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || (hdr && ((width|height) & 1)))
            throw MF_E_INVALIDMEDIATYPE;
        stride = int(MFGetAttributeUINT32(type.Get(), MF_MT_DEFAULT_STRIDE, UINT32(width * (hdr ? 2 : -4))));
        if (hdr) {
            MFVideoArea area{};
            if (displayAperture(native.Get(), area)) {
                offsetX = area.OffsetX.value;
                offsetY = area.OffsetY.value;
                if (offsetX < 0 || offsetY < 0 || area.Area.cx <= 0 || area.Area.cy <= 0 ||
                    area.Area.cx > width-offsetX || area.Area.cy > height-offsetY) throw MF_E_INVALIDMEDIATYPE;
                width = area.Area.cx;
                height = area.Area.cy;
            }
        }
        PROPVARIANT value{};
        check(stream.reader->GetPresentationAttribute(DWORD(MF_SOURCE_READER_MEDIASOURCE), MF_PD_DURATION, &value));
        HRESULT hr = PropVariantToInt64(value, &duration);
        PropVariantClear(&value);
        check(hr);
        if (duration <= 0) throw MF_E_INVALID_FILE_FORMAT;
        uint64_t fps = MFGetAttributeUINT64(type.Get(), MF_MT_FRAME_RATE, 0);
        nominal = (fps >> 32) && UINT32(fps) ? second*UINT32(fps)/int64_t(fps >> 32) : second/30;
    }

    void frame(int64_t ms, int w, int h, BYTE* bgra, uint16_t* half) {
        if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || (!bgra && !(hdr && half))) throw E_INVALIDARG;
        advance(std::clamp<int64_t>(ms, 0, durationMs())*10000 + 5000);
        if (w != width || h != height) {
            Filter::prepare(columns,w,width);
            Filter::prepare(rows,h,height);
        }
        ComPtr<IMFMediaBuffer> buffer;
        check(current->ConvertToContiguousBuffer(&buffer));
        if (hdr) return copyHdr(buffer.Get(),w,h,bgra,half);
        ComPtr<IMF2DBuffer> surface;
        if (SUCCEEDED(buffer.As(&surface))) {
            BYTE* first = nullptr;
            LONG pitch = 0;
            check(surface->Lock2D(&first, &pitch));
            copySdr(first,pitch,w,h,bgra);
            check(surface->Unlock2D());
        } else {
            BufferLock lock(buffer.Get());
            auto pitch = std::abs(int64_t(stride));
            if (pitch < width*4 || lock.size < (height-1)*pitch + width*4) throw MF_E_BUFFERTOOSMALL;
            copySdr(lock.data+(stride < 0 ? (height-1)*pitch : 0),stride,w,h,bgra);
        }
    }
};
}

RG_API HRESULT rg_reader_dimensions(const char* path, int* w, int* h) noexcept {
    return media::invoke([&] {
        media::Runtime runtime;
        media::ComPtr<IMFSourceReader> reader;
        media::check(MFCreateSourceReaderFromURL(media::pathFromUtf8(path).c_str(), nullptr, &reader));
        media::ComPtr<IMFMediaType> type;
        media::check(reader->GetNativeMediaType(DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, &type));
        MFVideoArea area{};
        if (media::displayAperture(type.Get(), area)) {
            *w = area.Area.cx;
            *h = area.Area.cy;
        } else {
            UINT32 width, height;
            media::check(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &width, &height));
            *w = int(width);
            *h = int(height);
        }
    });
}

RG_API HRESULT rg_reader_open(const char* path, media::VideoReader** reader, int* w, int* h,
    int64_t* duration, int* hdr, int* tracks) noexcept {
    *reader = nullptr;
    return media::invoke([&] {
        auto result = std::make_unique<media::VideoReader>(media::pathFromUtf8(path));
        *w = result->width;
        *h = result->height;
        *duration = result->durationMs();
        *hdr = result->hdr;
        *tracks = result->tracks();
        *reader = result.release();
    });
}

RG_API HRESULT rg_reader_frame(media::VideoReader* reader, int64_t ms, int w, int h, BYTE* bgra, uint16_t* scRgb) noexcept {
    return media::invoke([&] { reader->frame(ms,w,h,bgra,scRgb); });
}

RG_API double rg_reader_fps(media::VideoReader* reader) noexcept { return reader->frameRate(); }
RG_API void rg_reader_close(media::VideoReader* reader) noexcept { delete reader; }
