#include "bgra.h"
#include <wrl/implements.h>
#include <tuple>

namespace media::camera {
constexpr DWORD video = DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM);

ComPtr<IMFAttributes> deviceAttributes() {
    ComPtr<IMFAttributes> attributes;
    check(MFCreateAttributes(&attributes, 2));
    check(attributes->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID));
    return attributes;
}

struct Devices {
    IMFActivate** items{};
    UINT32 count{};

    ~Devices() {
        for (UINT32 i = 0; i < count; ++i) items[i]->Release();
        CoTaskMemFree(items);
    }
};

std::string property(IMFActivate* device, REFGUID key) {
    UINT32 length = 0;
    if (FAILED(device->GetStringLength(key, &length)) || !length) return {};
    std::wstring wide(length+1, 0);
    if (FAILED(device->GetString(key, wide.data(), length+1, nullptr))) return {};
    int bytes = WideCharToMultiByte(CP_UTF8, 0, wide.data(), int(length), nullptr, 0, nullptr, nullptr);
    std::string result(bytes, 0);
    WideCharToMultiByte(CP_UTF8, 0, wide.data(), int(length), result.data(), bytes, nullptr, nullptr);
    return result;
}

class Callback final : public Microsoft::WRL::RuntimeClass<
    Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>, IMFSourceReaderCallback> {
public:
    HANDLE ready = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    HRESULT status = S_OK;
    DWORD flags = 0;
    ComPtr<IMFSample> sample;

    ~Callback() {
        if (ready) CloseHandle(ready);
    }

    HRESULT STDMETHODCALLTYPE OnReadSample(HRESULT result, DWORD, DWORD streamFlags,
                                             LONGLONG, IMFSample* current) override {
        status = result;
        flags = streamFlags;
        sample = current;
        SetEvent(ready);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnFlush(DWORD) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnEvent(DWORD, IMFMediaEvent*) override { return S_OK; }
};

class Camera {
    Runtime runtime;
    ComPtr<Callback> callback;
    ComPtr<IMFSourceReader> reader;
    bool pending = false;
    LONG stride = 0;

    void selectPreviewMode() {
        ComPtr<IMFMediaType> current;
        if (FAILED(reader->GetCurrentMediaType(video, &current))) return;
        UINT32 w = 0, h = 0;
        if (FAILED(MFGetAttributeSize(current.Get(), MF_MT_FRAME_SIZE, &w, &h))) return;
        if (w <= 1280 && h <= 720) return;

        // Use a native preview resolution instead of scaling every 4K frame
        // for an inset that is at most 480 pixels wide.
        ComPtr<IMFMediaType> preferred;
        std::tuple<bool, int, int> best{};
        for (DWORD i = 0;; ++i) {
            ComPtr<IMFMediaType> type;
            if (FAILED(reader->GetNativeMediaType(video, i, &type))) break;
            if (FAILED(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h))
                || w < 480 || w > 1280 || h < 360 || h > 720) continue;
            UINT32 num = 0, den = 0;
            if (FAILED(MFGetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, &num, &den)) || !den) continue;
            int fps = int(num / den);
            auto score = std::make_tuple(fps < 24, 720 - int(h), std::abs(fps - 30));
            if (!preferred || score < best) {
                best = score;
                preferred = std::move(type);
            }
        }
        if (preferred) reader->SetCurrentMediaType(video, nullptr, preferred.Get());
    }

    void readFormat() {
        ComPtr<IMFMediaType> type;
        check(reader->GetCurrentMediaType(video, &type));
        GUID subtype{};
        check(type->GetGUID(MF_MT_SUBTYPE, &subtype));
        UINT32 w = 0, h = 0;
        check(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h));
        if (subtype != MFVideoFormat_RGB32 || !w || !h || w > 16384 || h > 16384 || w*h > 33554432
            || (width && (width != int(w) || height != int(h)))) throw MF_E_INVALIDMEDIATYPE;
        width = int(w);
        height = int(h);
        stride = LONG(MFGetAttributeUINT32(type.Get(), MF_MT_DEFAULT_STRIDE, UINT32(-4*width)));
    }

public:
    int width = 0, height = 0;

    explicit Camera(const std::wstring& id) {
        callback = Microsoft::WRL::Make<Callback>();
        if (!callback || !callback->ready) throw E_OUTOFMEMORY;
        ComPtr<IMFAttributes> attributes;
        check(MFCreateAttributes(&attributes, 2));
        check(attributes->SetUnknown(MF_SOURCE_READER_ASYNC_CALLBACK, callback.Get()));
        check(attributes->SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, TRUE));
        auto device = deviceAttributes();
        check(device->SetString(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, id.c_str()));
        ComPtr<IMFMediaSource> source;
        check(MFCreateDeviceSource(device.Get(), &source));
        HRESULT hr = MFCreateSourceReaderFromMediaSource(source.Get(), attributes.Get(), &reader);
        if (FAILED(hr)) {
            source->Shutdown();
            throw hr;
        }
        selectPreviewMode();
        auto target = mediaType(MFMediaType_Video, MFVideoFormat_RGB32);
        check(reader->SetCurrentMediaType(video, nullptr, target.Get()));
        readFormat();
    }

    ~Camera() {
        if (pending) reader->Flush(video);
    }

    bool frame(BYTE* bgra, DWORD timeout) {
        // Only one asynchronous request can own the callback at a time. A
        // timed-out poll leaves that request pending for the next call.
        if (!pending) {
            check(reader->ReadSample(video, 0, nullptr, nullptr, nullptr, nullptr));
            pending = true;
        }
        DWORD result = WaitForSingleObject(callback->ready, timeout);
        if (result == WAIT_TIMEOUT) return false;
        if (result != WAIT_OBJECT_0) throw E_FAIL;
        pending = false;
        check(callback->status);
        if (callback->flags & (MF_SOURCE_READERF_ENDOFSTREAM | MF_SOURCE_READERF_ERROR)) throw MF_E_END_OF_STREAM;
        if (callback->flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) readFormat();
        auto sample = std::move(callback->sample);
        if (!sample) return false;

        copyBgra(sample.Get(), bgra, width, height, stride);
        return true;
    }
};
}

RG_API HRESULT rg_camera_list(void (__cdecl* add)(void*, const char*, const char*), void* context) noexcept {
    return media::invoke([&] {
        media::Runtime runtime;
        media::camera::Devices devices;
        media::check(MFEnumDeviceSources(media::camera::deviceAttributes().Get(), &devices.items, &devices.count));
        for (UINT32 i = 0; i < devices.count; ++i) {
            auto item = devices.items[i];
            auto id = media::camera::property(item, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK);
            if (id.empty()) continue;
            auto name = media::camera::property(item, MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME);
            add(context, id.c_str(), name.empty() ? id.c_str() : name.c_str());
        }
    });
}

RG_API HRESULT rg_camera_open(const char* id, media::camera::Camera** handle, int* width, int* height) noexcept {
    *handle = nullptr;
    return media::invoke([&] {
        auto camera = std::make_unique<media::camera::Camera>(media::pathFromUtf8(id));
        *width = camera->width;
        *height = camera->height;
        *handle = camera.release();
    });
}

RG_API HRESULT rg_camera_frame(media::camera::Camera* handle, BYTE* bgra, int timeoutMs) noexcept {
    bool delivered = false;
    auto result = media::invoke([&] { delivered = handle->frame(bgra, DWORD(timeoutMs)); });
    return FAILED(result) ? result : delivered ? S_OK : S_FALSE;
}

RG_API void rg_camera_close(media::camera::Camera* handle) noexcept { delete handle; }
