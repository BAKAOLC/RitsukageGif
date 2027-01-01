#include "color.h"
#include "writer.h"
#include <codecapi.h>

namespace media {
struct VideoFormat {
    int width, height, fps, quality;
    bool hdr;
    int pitch() const { return (width + 1) & ~1; }
    int lines() const { return (height + 1) & ~1; }
    int bytes() const { return pitch() * lines() * 3 / (hdr ? 1 : 2); }

    ComPtr<IMFMediaType> type(bool compressed) const {
        auto format = mediaType(MFMediaType_Video,
            hdr ? (compressed ? MFVideoFormat_HEVC : MFVideoFormat_P010)
                : (compressed ? MFVideoFormat_H264 : MFVideoFormat_NV12));
        check(MFSetAttributeSize(format.Get(), MF_MT_FRAME_SIZE, pitch(), lines()));
        check(MFSetAttributeRatio(format.Get(), MF_MT_FRAME_RATE, fps, 1));
        check(MFSetAttributeRatio(format.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
        check(format->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        check(format->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235));
        check(format->SetUINT32(MF_MT_YUV_MATRIX, hdr ? MFVideoTransferMatrix_BT2020_10 : MFVideoTransferMatrix_BT709));
        check(format->SetUINT32(MF_MT_VIDEO_PRIMARIES, hdr ? MFVideoPrimaries_BT2020 : MFVideoPrimaries_BT709));
        check(format->SetUINT32(MF_MT_TRANSFER_FUNCTION, hdr ? MFVideoTransFunc_2084 : MFVideoTransFunc_709));
        if (compressed) {
            int64_t bitrate = int64_t(pitch()) * lines() * fps * (1875 + quality * quality) / 60000;
            check(format->SetUINT32(MF_MT_AVG_BITRATE, UINT32(std::clamp<int64_t>(bitrate, 250000, 70000000))));
            if (hdr) check(format->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_10));
        } else {
            check(format->SetUINT32(MF_MT_DEFAULT_STRIDE, pitch() * (hdr ? 2 : 1)));
            check(format->SetUINT32(MF_MT_FIXED_SIZE_SAMPLES, TRUE));
            check(format->SetUINT32(MF_MT_SAMPLE_SIZE, bytes()));
        }
        return format;
    }
};

struct Track {
    DWORD id{};
    int64_t frames{};
};

class Writer final : public Output {
    Runtime runtime;
    ComPtr<IMFSinkWriter> writer;
    VideoFormat format;
    Track video;
    std::vector<Track> audio;

    template<typename F>
    void write(Track& track, int size, int64_t first, int64_t end, int frequency, F fill) {
        if (!writer) throw MF_E_NOTACCEPTING;
        ComPtr<IMFMediaBuffer> buffer;
        check(MFCreateAlignedMemoryBuffer(size, MF_64_BYTE_ALIGNMENT, &buffer));
        {
            BufferLock lock(buffer.Get());
            fill(lock.data);
        }
        check(buffer->SetCurrentLength(size));
        ComPtr<IMFSample> sample;
        check(MFCreateSample(&sample));
        check(sample->AddBuffer(buffer.Get()));
        auto time = [frequency](int64_t index) {
            return index / frequency * second + index % frequency * second / frequency;
        };
        check(sample->SetSampleTime(time(first)));
        check(sample->SetSampleDuration(time(end) - time(first)));
        check(writer->WriteSample(track.id, sample.Get()));
        track.frames = end;
    }

public:
    Writer(const wchar_t* path, VideoFormat info, int tracks) : format(info), audio(tracks) {
        ComPtr<IMFAttributes> attrs;
        check(MFCreateAttributes(&attrs, 2));
        check(attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE));
        check(attrs->SetGUID(MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4));
        ComPtr<IMFByteStream> stream;
        if (path) {
            check(MFCreateFile(MF_ACCESSMODE_READWRITE, MF_OPENMODE_DELETE_IF_EXIST,
                MF_FILEFLAGS_NONE, path, &stream));
        } else {
            // Probe the entire Main10 pipeline without writing a file.
            ComPtr<IStream> memory;
            check(CreateStreamOnHGlobal(nullptr, TRUE, &memory));
            check(MFCreateMFByteStreamOnStream(memory.Get(), &stream));
        }
        check(MFCreateSinkWriterFromURL(nullptr, stream.Get(), attrs.Get(), &writer));
        check(writer->AddStream(info.type(true).Get(), &video.id));
        for (auto& track : audio) check(writer->AddStream(audioType(true).Get(), &track.id));
        check(writer->SetInputMediaType(video.id, info.type(false).Get(), nullptr));
        if (info.hdr) {
            // A Main10 encoder that inserts an 8-bit converter loses the highlights.
            ComPtr<IMFSinkWriterEx> extended;
            check(writer.As(&extended));
            ComPtr<IMFTransform> encoder;
            GUID category{}, input{};
            check(extended->GetTransformForStream(video.id, 0, &category, &encoder));
            if (category != MFT_CATEGORY_VIDEO_ENCODER) throw MF_E_INVALIDMEDIATYPE;
            ComPtr<IMFMediaType> type;
            check(encoder->GetInputCurrentType(0, &type));
            check(type->GetGUID(MF_MT_SUBTYPE, &input));
            if (input != MFVideoFormat_P010) throw MF_E_INVALIDMEDIATYPE;
            check(encoder->GetOutputCurrentType(0, &type));
            if (MFGetAttributeUINT32(type.Get(), MF_MT_MPEG2_PROFILE, 0) != eAVEncH265VProfile_Main_420_10)
                throw MF_E_INVALIDMEDIATYPE;
        }
        for (auto& track : audio)
            check(writer->SetInputMediaType(track.id, audioType(false).Get(), nullptr));
        if (path) check(writer->BeginWriting());
    }

    void writeVideo(const void* data, int bytes, int64_t index) override {
        int count = format.width * format.height * (format.hdr ? 8 : 4);
        if (index < video.frames || !data || bytes < count) throw E_INVALIDARG;
        write(video, format.bytes(), index, index+1, format.fps, [&](BYTE* output) {
            if (format.hdr) {
                toP010(static_cast<const uint16_t*>(data), format.width, format.height,
                    reinterpret_cast<uint16_t*>(output));
            } else {
                toNv12(static_cast<const BYTE*>(data), format.width, format.height, output);
            }
        });
    }

    void writeAudio(int index, const float* pcm, int samples) override {
        if (size_t(index) >= audio.size() || !pcm || samples <= 0 || samples > INT_MAX/2 || samples % 2)
            throw E_INVALIDARG;
        auto& track = audio[index];
        write(track, samples*2, track.frames, track.frames+samples/2, rate, [&](BYTE* output) {
            auto values = reinterpret_cast<int16_t*>(output);
            for (int i = 0; i < samples; ++i)
                values[i] = int16_t(std::clamp(pcm[i] * 32768.f, -32768.f, 32767.f));
        });
    }

    void finish() override {
        if (!writer || !video.frames || std::any_of(audio.begin(), audio.end(), [](Track t) { return t.frames == 0; }))
            throw MF_E_INVALIDREQUEST;
        check(writer->Finalize());
        writer.Reset();
    }
};

static bool available(const GUID& category, const GUID& major, const GUID& subtype) {
    MFT_REGISTER_TYPE_INFO format{major, subtype};
    UINT32 count = 0;
    IMFActivate** transforms = nullptr;
    if (FAILED(MFTEnumEx(category, MFT_ENUM_FLAG_ALL, nullptr, &format, &transforms, &count))) return false;
    for (UINT32 i = 0; i < count; ++i) transforms[i]->Release();
    CoTaskMemFree(transforms);
    return count != 0;
}
}

RG_API int rg_capabilities() noexcept {
    using namespace media;
    int flags = webmFlags;
    invoke([&] {
        Runtime runtime;
        if (available(MFT_CATEGORY_VIDEO_ENCODER, MFMediaType_Video, MFVideoFormat_H264)) flags |= 1;
        if (available(MFT_CATEGORY_AUDIO_ENCODER, MFMediaType_Audio, MFAudioFormat_AAC)) flags |= 2;
        if (available(MFT_CATEGORY_VIDEO_ENCODER, MFMediaType_Video, MFVideoFormat_HEVC)) {
            static const bool main10 = SUCCEEDED(invoke([] { Writer probe(nullptr, {1280,720,30,75,true}, 0); }));
            if (main10) flags |= 4;
        }
    });
    return flags;
}

RG_API HRESULT rg_writer_open(const char* path, int w, int h, int fps, int quality, int hdr, int tracks,
    media::Output** handle) noexcept {
    if (!handle) return E_POINTER;
    *handle = nullptr;
    if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || int64_t(w)*h > INT_MAX/(hdr ? 8 : 4)
        || fps <= 0 || fps > 100 || quality < 0 || quality > 100 || tracks < 0 || tracks > 8) return E_INVALIDARG;
    return media::invoke([&] {
        if (media::isWebM(path)) {
#ifdef RG_WEBM
            if (!hdr) {
                *handle = media::openWebM(path,w,h,fps,quality,tracks);
                return;
            }
#endif
            throw MF_E_UNSUPPORTED_BYTESTREAM_TYPE;
        }
        *handle = new media::Writer(media::pathFromUtf8(path).c_str(), {w,h,fps,quality,hdr != 0}, tracks);
    });
}

RG_API HRESULT rg_writer_video(media::Output* writer, const void* data, int bytes, int64_t index) noexcept {
    return media::invoke([&] { writer->writeVideo(data, bytes, index); });
}

RG_API HRESULT rg_writer_audio(media::Output* writer, int track, const float* stereo, int samples) noexcept {
    return media::invoke([&] { writer->writeAudio(track, stereo, samples); });
}

RG_API HRESULT rg_writer_finish(media::Output* writer) noexcept {
    return media::invoke([&] { writer->finish(); });
}

RG_API void rg_writer_close(media::Output* writer) noexcept { delete writer; }
