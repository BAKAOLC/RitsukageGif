#pragma once

#include <gst/app/gstappsink.h>
#include <gst/gst.h>
#include <stdint.h>
#include <string.h>

#define RG_API __attribute__((visibility("default")))
#define RG_INVALID ((int32_t)0x80070057)
#define RG_FAILED ((int32_t)0x80004005)
#define RG_UNSUPPORTED ((int32_t)0x80004001)
#define RG_TIMEOUT ((int32_t)0x800705b4)
#define RG_RATE 48000
#define RG_MAX_TRACKS 8
#define RG_WAIT (8 * GST_SECOND)

typedef struct {
    GstElement *player;
    GstAppSink *sink;
    GstBus *bus;
} RgStream;

int rg_stream_open(RgStream *stream, const char *path, int audio_index, double speed);
int rg_stream_next(RgStream *stream, GstSample **sample);
void rg_stream_clear(RgStream *stream);

RG_API int rg_capabilities(void);
RG_API int rg_writer_open(const char *path, int width, int height, int fps, int quality, int hdr,
                          int tracks, void **handle);
RG_API int rg_writer_video(void *handle, const void *data, int bytes, int64_t index);
RG_API int rg_writer_audio(void *handle, int track, const float *stereo, int samples);
RG_API int rg_writer_finish(void *handle);
RG_API void rg_writer_close(void *handle);

RG_API int rg_reader_open(const char *path, void **handle, int *width, int *height,
                          int64_t *duration_ms, int *hdr, int *tracks);
RG_API int rg_reader_frame(void *handle, int64_t position_ms, int width, int height,
                           uint8_t *bgra, uint16_t *sc_rgb);
RG_API double rg_reader_fps(void *handle);
RG_API void rg_reader_close(void *handle);

RG_API int rg_audio_open(const char *path, int64_t start_ms, int64_t end_ms, double speed,
                         const float *gains, int tracks, void **handle);
RG_API int rg_audio_read(void *handle, float *stereo, int capacity, int *frames_read);
RG_API void rg_audio_close(void *handle);

typedef int (*RgTsRead)(void *context, unsigned char *data, int capacity);
typedef int (*RgTsPublish)(void *context, const unsigned char *bgra, double pts_seconds);
RG_API int rg_ts_available(void);
RG_API int rg_ts_decode(int width, int height, void *context, RgTsRead read, RgTsPublish publish);
