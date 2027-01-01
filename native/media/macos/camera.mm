#include "media.h"

@interface RGCameraSink : NSObject <AVCaptureVideoDataOutputSampleBufferDelegate> {
    dispatch_semaphore_t ready;
    CVPixelBufferRef latest;
}
- (CVPixelBufferRef)takeFrame:(int)timeoutMs CF_RETURNS_RETAINED;
@end

@implementation RGCameraSink
- (instancetype)init {
    self = [super init];
    if (self) ready = dispatch_semaphore_create(0);
    return self;
}

- (void)dealloc {
    if (latest) CFRelease(latest);
}

- (void)captureOutput:(AVCaptureOutput*)output didOutputSampleBuffer:(CMSampleBufferRef)sample
    fromConnection:(AVCaptureConnection*)connection {
    auto pixel = CMSampleBufferGetImageBuffer(sample);
    if (!pixel) return;
    // One outstanding signal per pending frame. Slow consumers skip obsolete
    // frames without growing the queue or copying unconsumed camera images.
    @synchronized (self) {
        auto previous = latest;
        CFRetain(pixel);
        latest = pixel;
        if (previous) CFRelease(previous);
        else dispatch_semaphore_signal(ready);
    }
}

- (CVPixelBufferRef)takeFrame:(int)timeoutMs {
    const auto deadline = dispatch_time(DISPATCH_TIME_NOW, int64_t(timeoutMs) * NSEC_PER_MSEC);
    if (dispatch_semaphore_wait(ready, deadline)) return nullptr;
    @synchronized (self) {
        auto result = latest;
        latest = nullptr;
        return result;
    }
}
@end

namespace media {
static void authorizeCamera() {
    constexpr int denied = -2147024891; // E_ACCESSDENIED
    auto status = [AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeVideo];
    if (status == AVAuthorizationStatusNotDetermined) {
        require([NSBundle.mainBundle objectForInfoDictionaryKey:@"NSCameraUsageDescription"] != nil, denied);
        dispatch_semaphore_t response = dispatch_semaphore_create(0);
        [AVCaptureDevice requestAccessForMediaType:AVMediaTypeVideo completionHandler:^(BOOL) {
            dispatch_semaphore_signal(response);
        }];
        require(dispatch_semaphore_wait(response, dispatch_time(DISPATCH_TIME_NOW, 30 * NSEC_PER_SEC)) == 0, denied);
        status = [AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeVideo];
    }
    require(status == AVAuthorizationStatusAuthorized, denied);
}

class Camera {
    AVCaptureDevice* device;
    AVCaptureSession* session;
    AVCaptureVideoDataOutput* output;
    RGCameraSink* sink;
    dispatch_queue_t queue;
    Owned<CVPixelBufferRef> first;
    size_t width, height;

public:
    void start(const char* identifier, int* w, int* h) {
        device = *identifier ? [AVCaptureDevice deviceWithUniqueID:[NSString stringWithUTF8String:identifier]]
                             : [AVCaptureDevice defaultDeviceWithMediaType:AVMediaTypeVideo];
        require(device && [device hasMediaType:AVMediaTypeVideo]);
        authorizeCamera();
        auto input = [AVCaptureDeviceInput deviceInputWithDevice:device error:nullptr];
        require(input != nil);
        session = [AVCaptureSession new];
        require([session canAddInput:input]);
        [session addInput:input];
        if ([session canSetSessionPreset:AVCaptureSessionPreset1280x720])
            session.sessionPreset = AVCaptureSessionPreset1280x720;
        else if ([session canSetSessionPreset:AVCaptureSessionPreset640x480])
            session.sessionPreset = AVCaptureSessionPreset640x480;

        output = [AVCaptureVideoDataOutput new];
        output.alwaysDiscardsLateVideoFrames = YES;
        output.videoSettings = @{(__bridge NSString*)kCVPixelBufferPixelFormatTypeKey: @(kCVPixelFormatType_32BGRA)};
        require([session canAddOutput:output]);
        [session addOutput:output];
        queue = dispatch_queue_create("com.ritsukage.RitsukageGif.camera", DISPATCH_QUEUE_SERIAL);
        sink = [RGCameraSink new];
        [output setSampleBufferDelegate:sink queue:queue];
        [session startRunning];
        require(session.running);
        first.reset([sink takeFrame:5000]);
        require(first.value && CVPixelBufferGetPixelFormatType(first.value) == kCVPixelFormatType_32BGRA);
        width = CVPixelBufferGetWidth(first.value);
        height = CVPixelBufferGetHeight(first.value);
        *w = int(width);
        *h = int(height);
    }

    ~Camera() {
        [output setSampleBufferDelegate:nil queue:nullptr];
        [session stopRunning];
        if (queue) dispatch_sync(queue, ^{});
    }

    bool read(uint8_t* bgra, int timeoutMs) {
        Owned<CVPixelBufferRef> frame;
        if (first.value) std::swap(frame.value, first.value);
        else frame.reset([sink takeFrame:timeoutMs]);
        if (!frame.value) {
            require([device isConnected] && [session isRunning]);
            return false;
        }
        auto image = frame.value;
        require(CVPixelBufferGetPixelFormatType(image) == kCVPixelFormatType_32BGRA &&
            CVPixelBufferGetWidth(image) == width && CVPixelBufferGetHeight(image) == height);
        PixelLock lock(image, kCVPixelBufferLock_ReadOnly);
        auto* source = static_cast<const uint8_t*>(CVPixelBufferGetBaseAddress(image));
        const size_t stride = CVPixelBufferGetBytesPerRow(image);
        if (stride == width * 4) {
            std::memcpy(bgra, source, stride * height);
        } else {
            for (size_t y = 0; y < height; ++y)
                std::memcpy(bgra + y * width * 4, source + y * stride, width * 4);
        }
        return true;
    }
};
}

RG_API int rg_camera_list(void (*add)(void*, const char*, const char*), void* context) noexcept {
    if (!add) return media::invalid;
    return media::invoke([&] {
        auto types = [NSMutableArray arrayWithObject:AVCaptureDeviceTypeBuiltInWideAngleCamera];
#if __MAC_OS_X_VERSION_MAX_ALLOWED >= 140000
        if (@available(macOS 14.0, *)) {
            [types addObject:AVCaptureDeviceTypeExternal];
            [types addObject:AVCaptureDeviceTypeContinuityCamera];
        } else
#endif
        {
            [types addObject:AVCaptureDeviceTypeExternalUnknown];
        }
        auto discovery = [AVCaptureDeviceDiscoverySession discoverySessionWithDeviceTypes:types
            mediaType:AVMediaTypeVideo position:AVCaptureDevicePositionUnspecified];
        for (AVCaptureDevice* camera in discovery.devices)
            add(context, camera.uniqueID.UTF8String, camera.localizedName.UTF8String);
    });
}

RG_API int rg_camera_open(const char* identifier, media::Camera** handle, int* width, int* height) noexcept {
    if (!handle || !identifier || !width || !height) return media::invalid;
    *handle = nullptr;
    return media::invoke([&] {
        auto camera = std::make_unique<media::Camera>();
        camera->start(identifier, width, height);
        *handle = camera.release();
    });
}

RG_API int rg_camera_frame(media::Camera* handle, uint8_t* bgra, int timeoutMs) noexcept {
    if (!handle || !bgra || timeoutMs < 0) return media::invalid;
    bool received = false;
    int result = media::invoke([&] { received = handle->read(bgra, timeoutMs); });
    if (result < 0) return result;
    return received ? 0 : 1;
}

RG_API void rg_camera_close(media::Camera* handle) noexcept {
    @autoreleasepool { delete handle; }
}
