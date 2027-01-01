#include "bgra.h"
#include <wrl/implements.h>
#include <atomic>
#include <mutex>

namespace media::ts {
using ReadBytes = int (__cdecl*)(void*, BYTE*, int);
using Publish = int (__cdecl*)(void*, const BYTE*, double);
using Classic = Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>;
constexpr DWORD video = DWORD(MF_SOURCE_READER_FIRST_VIDEO_STREAM);

class Request final : public Microsoft::WRL::RuntimeClass<Classic, IMFAsyncCallback> {
public:
    ComPtr<IMFByteStream> source;
    BYTE* destination;
    ULONG requested;
    ULONG received = 0;

    Request(IMFByteStream* stream, BYTE* buffer, ULONG count)
        : source(stream), destination(buffer), requested(count) {}

    HRESULT STDMETHODCALLTYPE GetParameters(DWORD*, DWORD*) override { return E_NOTIMPL; }

    HRESULT STDMETHODCALLTYPE Invoke(IMFAsyncResult* work) override {
        auto result = static_cast<IMFAsyncResult*>(work->GetStateNoAddRef());
        result->SetStatus(source->Read(destination, requested, &received));
        return MFInvokeCallback(result);
    }
};

// A live pipe has no known length. The resolver and the MPEG-2 handler can
// both inspect the header, so retain only the initial probe for rewinding.
class ByteStream final : public Microsoft::WRL::RuntimeClass<Classic, IMFByteStream> {
    static constexpr ULONG prefixLimit = 1024 * 1024;
    std::mutex gate;
    std::atomic<bool> closed = false;
    ReadBytes readBytes;
    void* context;
    QWORD position = 0;
    QWORD nextRequest = 0;
    bool eof = false;
    std::vector<BYTE> prefix;

public:
    ByteStream(void* state, ReadBytes read) : readBytes(read), context(state) {}

    void detach() {
        closed = true;
        // Wake a managed read before waiting for it to leave the critical
        // section. Queued work items will see 'closed' without touching state.
        readBytes(context, nullptr, 0);
        std::lock_guard lock(gate);
        context = nullptr;
    }

    HRESULT STDMETHODCALLTYPE GetCapabilities(DWORD* flags) override {
        *flags = MFBYTESTREAM_IS_READABLE | MFBYTESTREAM_IS_SEEKABLE |
            MFBYTESTREAM_IS_REMOTE | MFBYTESTREAM_IS_PARTIALLY_DOWNLOADED;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetLength(QWORD*) override { return MF_E_BYTESTREAM_UNKNOWN_LENGTH; }
    HRESULT STDMETHODCALLTYPE SetLength(QWORD) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetCurrentPosition(QWORD* current) override {
        std::lock_guard lock(gate);
        *current = position;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetCurrentPosition(QWORD target) override {
        return Seek(msoBegin, LONGLONG(target), 0, nullptr);
    }
    HRESULT STDMETHODCALLTYPE IsEndOfStream(BOOL* ended) override {
        std::lock_guard lock(gate);
        *ended = eof && position >= prefix.size();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Read(BYTE* data, ULONG size, ULONG* received) override {
        *received = 0;
        return invoke([&] {
            std::lock_guard lock(gate);
            // The Windows transport parser requests 256 KiB blocks even on
            // live sources. Let it decode a short block without waiting for
            // seconds of low-bitrate input to accumulate.
            const ULONG requested = size;
            size = std::min<ULONG>(size, 4096);
            while (*received < size) {
                if (closed) throw MF_E_SHUTDOWN;
                ULONG left = size - *received;
                BYTE* dest = data + *received;
                if (position < prefix.size()) {
                    auto bytes = ULONG(std::min<QWORD>(left, prefix.size()-position));
                    std::memcpy(dest, prefix.data()+position, bytes);
                    position += bytes;
                    *received += bytes;
                    continue;
                }
                if (eof) break;
                int count = readBytes(context, dest, int(left));
                if (count < 0) throw E_ABORT;
                if (!count) {
                    eof = true;
                    break;
                }
                if (position < prefixLimit) {
                    auto saved = std::min<QWORD>(prefixLimit-position, count);
                    prefix.insert(prefix.end(), dest, dest+saved);
                }
                position += count;
                if (position > prefixLimit && !prefix.empty()) std::vector<BYTE>().swap(prefix);
                *received += count;
            }
            nextRequest += requested;
        });
    }

    HRESULT STDMETHODCALLTYPE BeginRead(BYTE* data, ULONG size, IMFAsyncCallback* callback, IUnknown* state) override {
        if (closed) return MF_E_SHUTDOWN;
        auto request = Microsoft::WRL::Make<Request>(this, data, size);
        if (!request) return E_OUTOFMEMORY;
        ComPtr<IMFAsyncResult> result;
        HRESULT hr = MFCreateAsyncResult(request.Get(), callback, state, &result);
        if (FAILED(hr)) return hr;
        return MFPutWorkItem(MFASYNC_CALLBACK_QUEUE_MULTITHREADED, request.Get(), result.Get());
    }

    HRESULT STDMETHODCALLTYPE EndRead(IMFAsyncResult* result, ULONG* count) override {
        ComPtr<IUnknown> object;
        HRESULT hr = result->GetObject(&object);
        if (FAILED(hr)) return hr;
        auto request = static_cast<Request*>(static_cast<IMFAsyncCallback*>(object.Get()));
        *count = request->received;
        return result->GetStatus();
    }

    HRESULT STDMETHODCALLTYPE Seek(MFBYTESTREAM_SEEK_ORIGIN origin, LONGLONG offset, DWORD, QWORD* current) override {
        std::lock_guard lock(gate);
        QWORD target = origin == msoBegin ? QWORD(offset) : position + QWORD(offset);
        // The parser advances by the requested block size after a short
        // read. Only that exact continuation denotes the next pipe byte.
        if (!(target == nextRequest && target > position && !eof)) {
            if (target != position && (position > prefix.size() || target > prefix.size()))
                return MF_E_BYTESTREAM_NOT_SEEKABLE;
            nextRequest = position = target;
        }
        if (current) *current = target;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Write(const BYTE*, ULONG, ULONG*) override { return E_ACCESSDENIED; }
    HRESULT STDMETHODCALLTYPE BeginWrite(const BYTE*, ULONG, IMFAsyncCallback*, IUnknown*) override { return E_ACCESSDENIED; }
    HRESULT STDMETHODCALLTYPE EndWrite(IMFAsyncResult*, ULONG*) override { return E_ACCESSDENIED; }
    HRESULT STDMETHODCALLTYPE Flush() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE Close() override {
        closed = true;
        return S_OK;
    }
};

struct Input {
    ComPtr<ByteStream> stream;
    ComPtr<IMFSourceReader> reader;
    Input(void* context, ReadBytes read) : stream(Microsoft::WRL::Make<ByteStream>(context, read)) {
        if (!stream) throw E_OUTOFMEMORY;
    }
    ~Input() { stream->detach(); }
};

ComPtr<IMFSourceReader> readerFor(IMFByteStream* stream, int width, int height) {
    ComPtr<IMFSourceResolver> resolver;
    check(MFCreateSourceResolver(&resolver));
    MF_OBJECT_TYPE type{};
    ComPtr<IUnknown> object;
    check(resolver->CreateObjectFromByteStream(stream, L"channel.ts", MF_RESOLUTION_MEDIASOURCE | MF_RESOLUTION_READ,
        nullptr, &type, &object));
    ComPtr<IMFMediaSource> source;
    check(object.As(&source));
    ComPtr<IMFAttributes> attrs;
    check(MFCreateAttributes(&attrs, 2));
    check(attrs->SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, TRUE));
    check(attrs->SetUINT32(MF_LOW_LATENCY, TRUE));
    ComPtr<IMFSourceReader> reader;
    auto result = MFCreateSourceReaderFromMediaSource(source.Get(), attrs.Get(), &reader);
    if (FAILED(result)) {
        source->Shutdown();
        throw result;
    }
    check(reader->SetStreamSelection(DWORD(MF_SOURCE_READER_ALL_STREAMS), FALSE));
    check(reader->SetStreamSelection(video, TRUE));
    auto target = mediaType(MFMediaType_Video, MFVideoFormat_RGB32);
    check(MFSetAttributeSize(target.Get(), MF_MT_FRAME_SIZE, width, height));
    check(reader->SetCurrentMediaType(video, nullptr, target.Get()));
    return reader;
}

LONG readStride(IMFSourceReader* reader, int width, int height) {
    ComPtr<IMFMediaType> type;
    check(reader->GetCurrentMediaType(video, &type));
    GUID format{};
    check(type->GetGUID(MF_MT_SUBTYPE, &format));
    UINT32 w = 0, h = 0;
    check(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &w, &h));
    if (format != MFVideoFormat_RGB32 || int(w) != width || int(h) != height) throw MF_E_INVALIDMEDIATYPE;
    return LONG(MFGetAttributeUINT32(type.Get(), MF_MT_DEFAULT_STRIDE, UINT32(-4*width)));
}

void decode(int width, int height, void* context, ReadBytes read, Publish publish) {
    Runtime runtime;
    Input input(context, read);
    auto& reader = input.reader;
    reader = readerFor(input.stream.Get(), width, height);
    auto stride = readStride(reader.Get(), width, height);
    std::vector<BYTE> pixels(size_t(width)*height*4);
    for (;;) {
        DWORD flags = 0;
        LONGLONG time = 0;
        ComPtr<IMFSample> sample;
        check(reader->ReadSample(video, 0, nullptr, &flags, &time, &sample));
        if (flags & MF_SOURCE_READERF_ERROR) throw MF_E_INVALID_FILE_FORMAT;
        if (flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) stride = readStride(reader.Get(), width, height);
        if (sample) {
            copyBgra(sample.Get(), pixels.data(), width, height, stride);
            if (publish(context, pixels.data(), double(time)/second) < 0) throw E_ABORT;
        }
        if (flags & MF_SOURCE_READERF_ENDOFSTREAM) return;
    }
}
}

RG_API int rg_ts_available() noexcept {
    auto result = media::invoke([] {
        media::Runtime runtime;
        media::ComPtr<IMFByteStreamHandler> plugin;
        media::check(CoCreateInstance(CLSID_MPEG2ByteStreamPlugin, nullptr, CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(&plugin)));
    });
    return SUCCEEDED(result) ? 1 : 0;
}

RG_API HRESULT rg_ts_decode(int width, int height, void* context, media::ts::ReadBytes read,
    media::ts::Publish publish) noexcept {
    if (width <= 0 || height <= 0 || int64_t(width)*height > 16*1024*1024) return E_INVALIDARG;
    return media::invoke([&] { media::ts::decode(width, height, context, read, publish); });
}
