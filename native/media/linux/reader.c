#include "media.h"
#include <gst/video/video.h>

void rg_stream_clear(RgStream *stream)
{
    if (stream->player) {
        gst_element_set_state(stream->player, GST_STATE_NULL);
        gst_object_unref(stream->player);
    }
    if (stream->bus) gst_object_unref(stream->bus);
    if (stream->sink) gst_object_unref(stream->sink);
}

static gboolean has_error(RgStream *stream)
{
    GstMessage *message = gst_bus_pop_filtered(stream->bus, GST_MESSAGE_ERROR);
    if (!message) return FALSE;
    gst_message_unref(message);
    return TRUE;
}

int rg_stream_open(RgStream *stream, const char *path, int audio_index, double speed)
{
    if (!gst_init_check(NULL, NULL, NULL)) return RG_UNSUPPORTED;
    gboolean audio = audio_index >= 0;
    GstElement *player = gst_element_factory_make("playbin", NULL);
    if (!player) return RG_UNSUPPORTED;
    stream->player = player;
    stream->bus = gst_element_get_bus(player);
    GstElement *sink = gst_element_factory_make("appsink", NULL);
    if (!sink) return RG_UNSUPPORTED;
    stream->sink = GST_APP_SINK(gst_object_ref_sink(sink));
    GstCaps *caps = gst_caps_from_string(audio ?
        "audio/x-raw,format=F32LE,layout=interleaved,channels=2,rate=48000" :
        "video/x-raw,format=BGRA");
    g_object_set(sink, "caps", caps, "sync", FALSE, "max-buffers", 2u,
                 "wait-on-eos", FALSE, "enable-last-sample", FALSE, NULL);
    gst_caps_unref(caps);

    // Only decode the requested branch. No sound device or video window is opened.
    gst_util_set_object_arg(G_OBJECT(player), "flags", audio ? "audio" : "video");
    char *uri = gst_filename_to_uri(path, NULL);
    if (!uri) return RG_INVALID;
    g_object_set(player, "uri", uri, audio ? "audio-sink" : "video-sink", sink, NULL);
    g_free(uri);
    if (audio && speed != 1.0) {
        GstElement *tempo = gst_element_factory_make("scaletempo", NULL);
        if (!tempo) return RG_UNSUPPORTED;
        gst_object_ref_sink(tempo);
        g_object_set(player, "audio-filter", tempo, NULL);
        gst_object_unref(tempo);
    }
    if (gst_element_set_state(player, GST_STATE_PAUSED) == GST_STATE_CHANGE_FAILURE)
        return RG_UNSUPPORTED;
    GstState state;
    GstStateChangeReturn result = gst_element_get_state(player, &state, NULL, RG_WAIT);
    if (result == GST_STATE_CHANGE_ASYNC) return RG_TIMEOUT;
    if (result == GST_STATE_CHANGE_FAILURE || state != GST_STATE_PAUSED || has_error(stream))
        return RG_UNSUPPORTED;
    if (audio) {
        int count = 0;
        g_object_get(player, "n-audio", &count, NULL);
        if (audio_index >= count) return RG_UNSUPPORTED;
        g_object_set(player, "current-audio", audio_index, NULL);
    }
    return 0;
}

int rg_stream_next(RgStream *stream, GstSample **sample)
{
    // A scrub generates state and latency messages even when decoding succeeds.
    if (has_error(stream)) return RG_FAILED;
    *sample = gst_app_sink_try_pull_sample(stream->sink, RG_WAIT);
    if (*sample) return 0;
    if (has_error(stream)) return RG_FAILED;
    return gst_app_sink_is_eos(stream->sink) ? 0 : RG_TIMEOUT;
}

static GstClockTime sample_time(GstSample *sample)
{
    GstClockTime pts = GST_BUFFER_PTS(gst_sample_get_buffer(sample));
    const GstSegment *segment = gst_sample_get_segment(sample);
    if (!GST_CLOCK_TIME_IS_VALID(pts) || !segment) return pts;
    return gst_segment_to_stream_time(segment, GST_FORMAT_TIME, pts);
}

typedef struct {
    RgStream stream;
    GstSample *frame;
    GstClockTime duration, start, end, frame_time;
    GstVideoInfo source, output;
    GstVideoConverter *converter;
} Reader;

double rg_reader_fps(void *handle)
{
    Reader *reader = handle;
    return (double)GST_SECOND / reader->frame_time;
}

void rg_reader_close(void *handle)
{
    Reader *reader = handle;
    if (!reader) return;
    if (reader->converter) gst_video_converter_free(reader->converter);
    if (reader->frame) gst_sample_unref(reader->frame);
    rg_stream_clear(&reader->stream);
    g_free(reader);
}

static int inspect(Reader *reader, const char *path, int *tracks)
{
    int status = rg_stream_open(&reader->stream, path, -1, 1.0);
    if (status < 0) return status;
    GstSample *sample = gst_app_sink_try_pull_preroll(reader->stream.sink, RG_WAIT);
    if (!sample) return RG_UNSUPPORTED;
    GstVideoInfo *info = &reader->source;
    gboolean valid = gst_video_info_from_caps(info, gst_sample_get_caps(sample));
    gst_sample_unref(sample);
    if (!valid || GST_VIDEO_INFO_FORMAT(info) != GST_VIDEO_FORMAT_BGRA ||
        info->colorimetry.transfer == GST_VIDEO_TRANSFER_SMPTE2084 ||
        info->colorimetry.transfer == GST_VIDEO_TRANSFER_ARIB_STD_B67) return RG_UNSUPPORTED;
    gint64 duration;
    if (!gst_element_query_duration(reader->stream.player, GST_FORMAT_TIME, &duration) || duration <= 0)
        return RG_UNSUPPORTED;
    reader->duration = duration;
    reader->frame_time = info->fps_n > 0 ?
        gst_util_uint64_scale(GST_SECOND, info->fps_d, info->fps_n) : GST_SECOND / 30;

    g_object_get(reader->stream.player, "n-audio", tracks, NULL);
    if (*tracks > RG_MAX_TRACKS) return RG_UNSUPPORTED;
    if (*tracks > 0) {
        RgStream probe = {0};
        status = rg_stream_open(&probe, path, 0, 1.0);
        if (status == 0) {
            GstSample *pcm = gst_app_sink_try_pull_preroll(probe.sink, RG_WAIT);
            if (pcm) gst_sample_unref(pcm);
            else status = RG_UNSUPPORTED;
        }
        rg_stream_clear(&probe);
        if (status < 0) return status;
    }
    return gst_element_set_state(reader->stream.player, GST_STATE_PLAYING) == GST_STATE_CHANGE_FAILURE ?
        RG_FAILED : 0;
}

int rg_reader_open(const char *path, void **handle, int *width, int *height, int64_t *duration_ms,
                   int *hdr, int *tracks)
{
    if (!handle || !path || !*path || !width || !height || !duration_ms || !hdr || !tracks)
        return RG_INVALID;
    *handle = NULL;
    Reader *reader = g_new0(Reader, 1);
    int status = inspect(reader, path, tracks);
    if (status < 0) {
        rg_reader_close(reader);
        return status;
    }
    *width = reader->source.width;
    *height = reader->source.height;
    *duration_ms = (reader->duration + GST_MSECOND - 1) / GST_MSECOND;
    *hdr = 0;
    *handle = reader;
    return 0;
}

static int frame_at(Reader *reader, GstClockTime position)
{
    // Preserve the decoder and current frame on short forward steps, including
    // repeated requests for the same position at different viewport sizes.
    if ((reader->frame && position < reader->start) || position > reader->end + GST_SECOND / 2) {
        if (!gst_element_seek_simple(reader->stream.player, GST_FORMAT_TIME,
                                     GST_SEEK_FLAG_FLUSH | GST_SEEK_FLAG_ACCURATE, position))
            return RG_FAILED;
        if (reader->frame) gst_sample_unref(reader->frame);
        reader->frame = NULL;
    }
    while (!reader->frame || position >= reader->end) {
        GstSample *sample;
        int status = rg_stream_next(&reader->stream, &sample);
        if (status < 0) return status;
        if (!sample) {
            if (!reader->frame) return RG_FAILED;
            reader->end = reader->duration;
            break;
        }
        GstClockTime start = sample_time(sample);
        GstClockTime duration = GST_BUFFER_DURATION(gst_sample_get_buffer(sample));
        if (!GST_CLOCK_TIME_IS_VALID(start)) start = reader->frame ? reader->end : position;
        if (!GST_CLOCK_TIME_IS_VALID(duration) || !duration) duration = reader->frame_time;
        if (reader->frame) gst_sample_unref(reader->frame);
        reader->frame = sample;
        reader->start = start;
        reader->end = start + duration;
    }
    return 0;
}

static int resize_frame(Reader *reader, GstVideoFrame *source, int width, int height, uint8_t *bgra)
{
    if (!reader->converter || reader->output.width != width || reader->output.height != height) {
        if (reader->converter) gst_video_converter_free(reader->converter);
        reader->converter = NULL;
        GstVideoInfo *output = &reader->output;
        if (!gst_video_info_set_format(output, GST_VIDEO_FORMAT_BGRA, width, height)) return RG_INVALID;
        output->fps_n = reader->source.fps_n;
        output->fps_d = reader->source.fps_d;
        output->colorimetry = reader->source.colorimetry;
        reader->converter = gst_video_converter_new(&reader->source, output, NULL);
        if (!reader->converter) return RG_FAILED;
    }
    gsize bytes = (gsize)width * height * 4;
    GstBuffer *buffer = gst_buffer_new_wrapped_full(0, bgra, bytes, 0, bytes, NULL, NULL);
    GstVideoFrame dest;
    gboolean mapped = gst_video_frame_map(&dest, &reader->output, buffer, GST_MAP_WRITE);
    if (mapped) {
        gst_video_converter_frame(reader->converter, source, &dest);
        gst_video_frame_unmap(&dest);
    }
    gst_buffer_unref(buffer);
    return mapped ? 0 : RG_FAILED;
}

int rg_reader_frame(void *handle, int64_t position_ms, int width, int height, uint8_t *bgra, uint16_t *sc_rgb)
{
    Reader *reader = handle;
    if (!reader || !bgra || width <= 0 || height <= 0 || (gint64)width * height > G_MAXINT / 4)
        return RG_INVALID;
    if (sc_rgb) return RG_UNSUPPORTED;
    // The managed editor passes frame time rounded to the nearest millisecond.
    GstClockTime position = (GstClockTime)MAX(0, position_ms) * GST_MSECOND + GST_MSECOND / 2;
    int status = frame_at(reader, MIN(position, reader->duration - 1));
    if (status < 0) return status;

    GstBuffer *buffer = gst_sample_get_buffer(reader->frame);
    GstVideoFrame src;
    if (!gst_video_frame_map(&src, &reader->source, buffer, GST_MAP_READ)) return RG_FAILED;
    if (width == reader->source.width && height == reader->source.height) {
        const uint8_t *pixels = GST_VIDEO_FRAME_PLANE_DATA(&src, 0);
        int pitch = GST_VIDEO_FRAME_PLANE_STRIDE(&src, 0);
        for (int y = 0; y < height; ++y)
            memcpy(bgra + (gsize)y * width * 4, pixels + (gssize)y * pitch, (gsize)width * 4);
    } else {
        status = resize_frame(reader, &src, width, height, bgra);
    }
    gst_video_frame_unmap(&src);
    return status;
}
