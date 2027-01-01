#pragma once

#include <windows.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#define RG_API extern "C" __declspec(dllexport)

namespace media {
using Microsoft::WRL::ComPtr;
constexpr int64_t second = 10'000'000;
constexpr int rate = 48'000;

inline void check(HRESULT result) {
    if (FAILED(result)) throw result;
}

template<class Function>
HRESULT invoke(Function action) noexcept {
    try {
        action();
        return S_OK;
    } catch (HRESULT error) {
        return error;
    } catch (const std::bad_alloc&) {
        return E_OUTOFMEMORY;
    } catch (...) {
        return E_FAIL;
    }
}

// Keep the MTA alive while managed async continuations migrate between threads.
struct Runtime {
    CO_MTA_USAGE_COOKIE cookie{};
    Runtime() {
        check(CoIncrementMTAUsage(&cookie));
        HRESULT hr = MFStartup(MF_VERSION);
        if (FAILED(hr)) {
            CoDecrementMTAUsage(cookie);
            throw hr;
        }
    }
    ~Runtime() {
        MFShutdown();
        CoDecrementMTAUsage(cookie);
    }
    Runtime(const Runtime&) = delete;
    Runtime& operator=(const Runtime&) = delete;
};

inline std::wstring pathFromUtf8(const char* path) {
    int size = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, nullptr, 0);
    if (size < 2) throw E_INVALIDARG;
    std::wstring wide(size, 0);
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, wide.data(), size);
    wide.resize(size - 1);
    return wide;
}

inline ComPtr<IMFMediaType> mediaType(const GUID& major, const GUID& subtype) {
    ComPtr<IMFMediaType> result;
    check(MFCreateMediaType(&result));
    check(result->SetGUID(MF_MT_MAJOR_TYPE, major));
    check(result->SetGUID(MF_MT_SUBTYPE, subtype));
    return result;
}

inline ComPtr<IMFMediaType> audioType(bool compressed) {
    auto type = mediaType(MFMediaType_Audio, compressed ? MFAudioFormat_AAC : MFAudioFormat_PCM);
    check(type->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, 2));
    check(type->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, rate));
    check(type->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16));
    check(type->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, compressed ? 20'000 : rate * 4));
    if (compressed) {
        check(type->SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0));
        check(type->SetUINT32(MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29));
    } else {
        check(type->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, 4));
    }
    return type;
}

struct BufferLock {
    IMFMediaBuffer* buffer;
    BYTE* data{};
    DWORD size{};
    explicit BufferLock(IMFMediaBuffer* buffer) : buffer(buffer) {
        check(buffer->Lock(&data, nullptr, &size));
    }
    ~BufferLock() { buffer->Unlock(); }
};

class Source {
public:
    ComPtr<IMFSourceReader> reader;
    DWORD index = DWORD(MF_SOURCE_READER_INVALID_STREAM_INDEX);
    int tracks = 0;
    Source(const std::wstring& path, int audioTrack, bool videoProcessing);
    void seek(int64_t position);
    ComPtr<IMFSample> read(int64_t& time, const GUID& format, uint64_t size = 0);
};
}
