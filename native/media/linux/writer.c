#include "media.h"
#include <gst/app/gstappsrc.h>

enum { H264 = 1, AAC = 2, VP9 = 8, OPUS = 16 };

typedef struct {
    GstAppSrc *source;
    guint64 frames;
} Track;

typedef struct {
    GstElement *pipeline;
    GstBus *bus;
    GstBufferPool *pool;
    Track video, audio[RG_MAX_TRACKS];
    int width, height, fps, tracks;
    gboolean finished;
} Writer;

static const char *h264_encoder;
static const char *aac_encoder;

static gboolean available(const char *name)
{
    GstElementFactory *factory = gst_element_factory_find(name);
    if (!factory) return FALSE;
    gst_object_unref(factory);
    return TRUE;
}

static const char *choose_encoder(const char *const *names)
{
    for (; *names; ++names) {
        GstElement *encoder = gst_element_factory_make(*names, NULL);
        if (!encoder) continue;
        // A registered GPU plugin may no longer have a usable render node.
        GstStateChangeReturn ready = gst_element_set_state(encoder, GST_STATE_READY);
        gst_element_set_state(encoder, GST_STATE_NULL);
        gst_object_unref(encoder);
        if (ready != GST_STATE_CHANGE_FAILURE) return *names;
    }
    return NULL;
}

static int capabilities(void)
{
    if (!gst_init_check(NULL, NULL, NULL) || !available("appsrc") || !available("videoconvert") ||
        !available("filesink") || !available("queue")) return 0;

    int flags = 0;
    if (available("mp4mux") && available("h264parse")) {
        const char *const encoders[] = {
            "vah264enc", "nvh264enc", "vaapih264enc", "x264enc", "openh264enc", NULL
        };
        h264_encoder = choose_encoder(encoders);
        if (h264_encoder) flags |= H264;
    }
    if (available("webmmux") && available("vp9enc")) flags |= VP9;
    if (available("audioconvert")) {
        if ((flags & H264) && available("aacparse")) {
            const char *const encoders[] = { "fdkaacenc", "voaacenc", "faac", "avenc_aac", NULL };
            aac_encoder = choose_encoder(encoders);
            if (aac_encoder) flags |= AAC;
        }
        if ((flags & VP9) && available("opusenc")) flags |= OPUS;
    }
    return flags;
}

int rg_capabilities(void)
{
    static gsize initialized;
    static int flags;
    if (g_once_init_enter(&initialized)) {
        flags = capabilities();
        g_once_init_leave(&initialized, 1);
    }
    return flags;
}

static GstElement *create_pipeline(const char *path, gboolean webm, int fps, int bits, int tracks)
{
    GString *s = g_string_new("appsrc name=video is-live=true format=time ! videoconvert ! ");
    if (webm) {
        g_string_append_printf(s, "video/x-raw,format=I420,colorimetry=bt709 ! vp9enc deadline=1 "
            "cpu-used=6 lag-in-frames=0 threads=4 target-bitrate=%d ! ", bits);
    } else {
        if (strcmp(h264_encoder, "x264enc") == 0) {
            g_string_append_printf(s, "video/x-raw,format=I420,colorimetry=bt709 ! x264enc "
                "speed-preset=veryfast tune=zerolatency key-int-max=%d bitrate=%d ! ", fps * 2, bits / 1000);
        } else if (strcmp(h264_encoder, "openh264enc") == 0) {
            g_string_append_printf(s, "video/x-raw,format=I420,colorimetry=bt709 ! openh264enc "
                "rate-control=bitrate gop-size=%d bitrate=%d ! ", fps * 2, bits);
        } else {
            g_string_append_printf(s, "video/x-raw,format=NV12,colorimetry=bt709 ! %s bitrate=%d ! ",
                                   h264_encoder, bits / 1000);
        }
        g_string_append(s, "h264parse ! video/x-h264,stream-format=avc,alignment=au ! ");
    }
    g_string_append_printf(s, "queue ! mux.video_0 %s name=mux ! filesink name=file sync=false async=false ",
                           webm ? "webmmux" : "mp4mux");
    for (int i = 0; i < tracks; ++i) {
        g_string_append_printf(s, "appsrc name=audio%d is-live=true format=time ! audioconvert ! ", i);
        if (webm) g_string_append(s, "opusenc bitrate=160000 ! ");
        else g_string_append_printf(s, "%s bitrate=160000 ! aacparse ! audio/mpeg,mpegversion=4,stream-format=raw ! ",
                                    aac_encoder);
        g_string_append_printf(s, "queue ! mux.audio_%d ", i);
    }

    GError *error = NULL;
    GstElement *pipeline = gst_parse_launch(s->str, &error);
    g_string_free(s, TRUE);
    if (error) {
        g_error_free(error);
        if (pipeline) gst_object_unref(pipeline);
        return NULL;
    }
    if (!pipeline) return NULL;
    GstElement *file = gst_bin_get_by_name(GST_BIN(pipeline), "file");
    g_object_set(file, "location", path, NULL);
    gst_object_unref(file);
    return pipeline;
}

void rg_writer_close(void *handle)
{
    Writer *writer = handle;
    if (!writer) return;
    gst_element_set_state(writer->pipeline, GST_STATE_NULL);
    gst_object_unref(writer->pipeline);
    gst_object_unref(writer->bus);
    gst_object_unref(writer->video.source);
    for (int i = 0; i < writer->tracks; ++i) gst_object_unref(writer->audio[i].source);
    gst_buffer_pool_set_active(writer->pool, FALSE);
    gst_object_unref(writer->pool);
    g_free(writer);
}

int rg_writer_open(const char *path, int width, int height, int fps, int quality, int hdr,
                   int tracks, void **handle)
{
    if (!handle) return RG_INVALID;
    *handle = NULL;
    if (!path || !*path || width < 1 || width > 16384 || height < 1 || height > 16384 ||
        fps < 1 || fps > 100 || quality < 0 || quality > 100 || tracks < 0 || tracks > RG_MAX_TRACKS)
        return RG_INVALID;
    const char *extension = strrchr(path, '.');
    gboolean webm = extension && g_ascii_strcasecmp(extension, ".webm") == 0;
    int required = webm ? VP9 : H264;
    if (tracks) required |= webm ? OPUS : AAC;
    if (hdr || (rg_capabilities() & required) != required) return RG_UNSUPPORTED;

    int w = (width + 1) & ~1, h = (height + 1) & ~1;
    gint64 rate = (gint64)w * h * fps * (1875 + quality * quality) / 60000;
    GstElement *pipeline = create_pipeline(path, webm, fps, (int)CLAMP(rate, 250000, 70000000), tracks);
    if (!pipeline) return RG_FAILED;
    Writer *writer = g_new0(Writer, 1);
    writer->pipeline = pipeline;
    writer->bus = gst_element_get_bus(pipeline);
    writer->width = width;
    writer->height = height;
    writer->fps = fps;
    writer->tracks = tracks;

    GstCaps *caps = gst_caps_new_simple("video/x-raw", "format", G_TYPE_STRING, "BGRA",
        "width", G_TYPE_INT, w, "height", G_TYPE_INT, h, "framerate", GST_TYPE_FRACTION, fps, 1, NULL);
    writer->video.source = GST_APP_SRC(gst_bin_get_by_name(GST_BIN(pipeline), "video"));
    gst_app_src_set_caps(writer->video.source, caps);
    gst_app_src_set_max_bytes(writer->video.source, (guint64)w * h * 4 * 2);
    writer->pool = gst_buffer_pool_new();
    GstStructure *config = gst_buffer_pool_get_config(writer->pool);
    gst_buffer_pool_config_set_params(config, caps, w * h * 4, 0, 0);
    gst_caps_unref(caps);

    if (tracks) {
        caps = gst_caps_from_string("audio/x-raw,format=F32LE,channels=2,rate=48000,layout=interleaved");
        for (int i = 0; i < tracks; ++i) {
            char name[16];
            g_snprintf(name, sizeof(name), "audio%d", i);
            GstAppSrc *source = GST_APP_SRC(gst_bin_get_by_name(GST_BIN(pipeline), name));
            writer->audio[i].source = source;
            gst_app_src_set_caps(source, caps);
            gst_app_src_set_max_bytes(source, RG_RATE * 2 * sizeof(float));
        }
        gst_caps_unref(caps);
    }
    if (!gst_buffer_pool_set_config(writer->pool, config) ||
        !gst_buffer_pool_set_active(writer->pool, TRUE) ||
        gst_element_set_state(pipeline, GST_STATE_PLAYING) == GST_STATE_CHANGE_FAILURE) {
        rg_writer_close(writer);
        return RG_FAILED;
    }
    *handle = writer;
    return 0;
}

static int capacity(Writer *writer, Track *track)
{
    // Never block in appsrc after an encoder or the file sink has failed.
    guint64 max = gst_app_src_get_max_bytes(track->source);
    gint64 deadline = g_get_monotonic_time() + 5 * G_TIME_SPAN_SECOND;
    for (;;) {
        gboolean full = gst_app_src_get_current_level_bytes(track->source) >= max;
        GstMessage *message = gst_bus_timed_pop_filtered(writer->bus, full ? GST_MSECOND : 0,
                                                        GST_MESSAGE_ERROR | GST_MESSAGE_EOS);
        if (message) {
            gst_message_unref(message);
            return RG_FAILED;
        }
        if (!full) return 0;
        if (g_get_monotonic_time() >= deadline) return RG_TIMEOUT;
    }
}

static int submit(Track *track, GstBuffer *buffer, guint64 start, guint64 end, int rate)
{
    GstClockTime pts = gst_util_uint64_scale(start, GST_SECOND, rate);
    GST_BUFFER_PTS(buffer) = pts;
    GST_BUFFER_DURATION(buffer) = gst_util_uint64_scale(end, GST_SECOND, rate) - pts;
    if (gst_app_src_push_buffer(track->source, buffer) != GST_FLOW_OK) return RG_FAILED;
    track->frames = end;
    return 0;
}

int rg_writer_video(void *handle, const void *data, int bytes, int64_t index)
{
    Writer *writer = handle;
    if (!writer || writer->finished || !data || index < 0 || (guint64)index < writer->video.frames ||
        bytes < writer->width * writer->height * 4) return RG_INVALID;
    int status = capacity(writer, &writer->video);
    if (status < 0) return status;
    GstBuffer *buffer;
    if (gst_buffer_pool_acquire_buffer(writer->pool, &buffer, NULL) != GST_FLOW_OK) return RG_FAILED;
    GstMapInfo map;
    if (!gst_buffer_map(buffer, &map, GST_MAP_WRITE)) {
        gst_buffer_unref(buffer);
        return RG_FAILED;
    }
    const guint8 *source = data;
    int row = writer->width * 4, height = writer->height;
    int stride = (row + 7) & ~7;
    if (row == stride) memcpy(map.data, source, (gsize)row * height);
    else {
        for (int y = 0; y < height; ++y) {
            guint8 *dest = map.data + y * stride;
            memcpy(dest, source + y * row, row);
            memcpy(dest + row, dest + row - 4, 4);
        }
    }
    if (height & 1) memcpy(map.data + height * stride, map.data + (height - 1) * stride, stride);
    gst_buffer_unmap(buffer, &map);
    return submit(&writer->video, buffer, index, (guint64)index + 1, writer->fps);
}

int rg_writer_audio(void *handle, int track, const float *stereo, int samples)
{
    Writer *writer = handle;
    if (!writer || writer->finished || track < 0 || track >= writer->tracks || !stereo ||
        samples <= 0 || samples % 2) return RG_INVALID;
    Track *audio = &writer->audio[track];
    int status = capacity(writer, audio);
    if (status < 0) return status;
    gsize size = (gsize)samples * sizeof(float);
    GstBuffer *buffer = gst_buffer_new_allocate(NULL, size, NULL);
    if (!buffer) return RG_FAILED;
    gst_buffer_fill(buffer, 0, stereo, size);
    return submit(audio, buffer, audio->frames, audio->frames + samples / 2, RG_RATE);
}

int rg_writer_finish(void *handle)
{
    Writer *writer = handle;
    if (!writer || writer->finished || !writer->video.frames) return RG_INVALID;
    writer->finished = TRUE;
    if (gst_app_src_end_of_stream(writer->video.source) != GST_FLOW_OK) return RG_FAILED;
    for (int i = 0; i < writer->tracks; ++i) {
        Track *track = &writer->audio[i];
        if (!track->frames || gst_app_src_end_of_stream(track->source) != GST_FLOW_OK) return RG_FAILED;
    }
    GstMessage *message = gst_bus_timed_pop_filtered(writer->bus, 30 * GST_SECOND,
                                                    GST_MESSAGE_EOS | GST_MESSAGE_ERROR);
    if (!message) return RG_TIMEOUT;
    gboolean complete = GST_MESSAGE_TYPE(message) == GST_MESSAGE_EOS;
    gst_message_unref(message);
    gst_element_set_state(writer->pipeline, GST_STATE_NULL);
    return complete ? 0 : RG_FAILED;
}
