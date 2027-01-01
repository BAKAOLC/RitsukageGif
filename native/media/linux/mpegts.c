#include "media.h"
#include <gst/app/gstappsrc.h>
#include <gst/video/video.h>

typedef struct {
    void *context;
    RgTsRead read;
    RgTsPublish publish;
    gint state;
    guint8 *packed;
    GstClockTime next_pts;
    gboolean published;
} Transport;

enum { READING, DONE, FAILED };

// A TS can contain audio, metadata and several video streams. Link the first video only.
static void link_video(GstElement *demux, GstPad *pad, gpointer data)
{
    (void)demux;
    GstPad *sink = data;
    if (g_str_has_prefix(GST_PAD_NAME(pad), "video_") && !gst_pad_is_linked(sink))
        gst_pad_link(pad, sink);
}

static GstElement *create_pipeline(int width, int height)
{
    char *description = g_strdup_printf(
        "appsrc name=input is-live=true format=bytes caps=\"video/mpegts,systemstream=(boolean)true\" ! "
        "tsdemux name=demux "
        "decodebin name=decoder ! videoscale add-borders=false ! videoconvert ! "
        "video/x-raw,format=BGRA,width=%d,height=%d,pixel-aspect-ratio=1/1 ! "
        "appsink name=output async=false sync=false max-buffers=1 enable-last-sample=false wait-on-eos=false",
        width, height);
    GError *error = NULL;
    GstElement *pipeline = gst_parse_launch(description, &error);
    g_free(description);
    if (error || !pipeline) {
        g_clear_error(&error);
        if (pipeline) gst_object_unref(pipeline);
        return NULL;
    }
    GstElement *demux = gst_bin_get_by_name(GST_BIN(pipeline), "demux");
    GstElement *decoder = gst_bin_get_by_name(GST_BIN(pipeline), "decoder");
    GstPad *sink = gst_element_get_static_pad(decoder, "sink");
    g_signal_connect_object(demux, "pad-added", G_CALLBACK(link_video), sink, 0);
    if (g_object_class_find_property(G_OBJECT_GET_CLASS(demux), "latency"))
        g_object_set(demux, "latency", 0, NULL);
    gst_object_unref(sink);
    gst_object_unref(decoder);
    gst_object_unref(demux);
    return pipeline;
}

int rg_ts_available(void)
{
    if (!gst_init_check(NULL, NULL, NULL)) return 0;
    GstElement *pipeline = create_pipeline(320, 180);
    if (!pipeline) return 0;
    gst_object_unref(pipeline);
    GstCaps *formats = gst_caps_from_string(
        "video/mpeg,mpegversion=2,systemstream=false;video/x-h264;video/x-h265");
    GList *decoders = gst_element_factory_list_get_elements(
        GST_ELEMENT_FACTORY_TYPE_DECODER | GST_ELEMENT_FACTORY_TYPE_MEDIA_VIDEO, GST_RANK_MARGINAL);
    GList *matches = gst_element_factory_list_filter(decoders, formats, GST_PAD_SINK, FALSE);
    int available = matches != NULL;
    gst_plugin_feature_list_free(matches);
    gst_plugin_feature_list_free(decoders);
    gst_caps_unref(formats);
    return available;
}

static void feed(GstAppSrc *source, guint length, gpointer data)
{
    (void)length;
    Transport *input = data;
    if (g_atomic_int_get(&input->state) != READING) return;
    GstBuffer *buffer = gst_buffer_new_allocate(NULL, 65536, NULL);
    GstMapInfo map;
    int count = -1;
    if (buffer && gst_buffer_map(buffer, &map, GST_MAP_WRITE)) {
        count = input->read(input->context, map.data, (int)map.size);
        gst_buffer_unmap(buffer, &map);
    }
    if (count > 0) {
        gst_buffer_resize(buffer, 0, count);
        if (gst_app_src_push_buffer(source, buffer) != GST_FLOW_OK)
            g_atomic_int_set(&input->state, FAILED);
        return;
    }
    if (buffer) gst_buffer_unref(buffer);
    g_atomic_int_set(&input->state, count == 0 ? DONE : FAILED);
    gst_app_src_end_of_stream(source);
}

static int publish_frame(Transport *input, GstSample *sample, int width, int height)
{
    GstVideoInfo info;
    GstVideoFrame frame;
    GstBuffer *buffer = gst_sample_get_buffer(sample);
    if (!gst_video_info_from_caps(&info, gst_sample_get_caps(sample)) ||
        info.width != width || info.height != height || GST_VIDEO_INFO_FORMAT(&info) != GST_VIDEO_FORMAT_BGRA ||
        !gst_video_frame_map(&frame, &info, buffer, GST_MAP_READ)) return RG_FAILED;
    const guint8 *pixels = GST_VIDEO_FRAME_PLANE_DATA(&frame, 0);
    int pitch = GST_VIDEO_FRAME_PLANE_STRIDE(&frame, 0);
    int row = width * 4;
    if (pitch != row) {
        if (!input->packed) input->packed = g_malloc((gsize)row * height);
        for (int y = 0; y < height; ++y)
            memcpy(input->packed + y * row, pixels + (gssize)y * pitch, row);
        pixels = input->packed;
    }
    GstClockTime pts = GST_BUFFER_PTS(buffer);
    if (!GST_CLOCK_TIME_IS_VALID(pts)) pts = input->next_pts;
    GstClockTime duration = GST_BUFFER_DURATION(buffer);
    if (!GST_CLOCK_TIME_IS_VALID(duration) && info.fps_n > 0)
        duration = gst_util_uint64_scale(GST_SECOND, info.fps_d, info.fps_n);
    input->next_pts = pts + (GST_CLOCK_TIME_IS_VALID(duration) ? duration : GST_SECOND / 30);
    int status = input->publish(input->context, pixels, (double)pts / GST_SECOND);
    gst_video_frame_unmap(&frame);
    input->published = TRUE;
    return status == 0 ? 0 : RG_FAILED;
}

int rg_ts_decode(int width, int height, void *context, RgTsRead read, RgTsPublish publish)
{
    if (!read || !publish || width <= 0 || height <= 0 || width > 16384 || height > 16384 ||
        width * height > 16 * 1024 * 1024) return RG_INVALID;
    if (!gst_init_check(NULL, NULL, NULL)) return RG_UNSUPPORTED;
    GstElement *pipeline = create_pipeline(width, height);
    if (!pipeline) return RG_UNSUPPORTED;
    GstAppSrc *source = GST_APP_SRC(gst_bin_get_by_name(GST_BIN(pipeline), "input"));
    GstAppSink *sink = GST_APP_SINK(gst_bin_get_by_name(GST_BIN(pipeline), "output"));
    GstBus *bus = gst_element_get_bus(pipeline);
    Transport input = { .context = context, .read = read, .publish = publish };
    GstAppSrcCallbacks callbacks = { .need_data = feed };
    gst_app_src_set_callbacks(source, &callbacks, &input, NULL);
    int status = RG_FAILED;
    gint64 deadline = 0;
    if (gst_element_set_state(pipeline, GST_STATE_PLAYING) != GST_STATE_CHANGE_FAILURE) {
        while (g_atomic_int_get(&input.state) != FAILED) {
            GstMessage *error = gst_bus_pop_filtered(bus, GST_MESSAGE_ERROR);
            if (error) {
                gst_message_unref(error);
                break;
            }
            GstSample *sample = gst_app_sink_try_pull_sample(sink, 100 * GST_MSECOND);
            if (sample) {
                int result = publish_frame(&input, sample, width, height);
                gst_sample_unref(sample);
                if (result < 0) break;
                deadline = 0;
            } else if (gst_app_sink_is_eos(sink)) {
                if (input.published && g_atomic_int_get(&input.state) == DONE) status = 0;
                break;
            } else if (g_atomic_int_get(&input.state) == DONE) {
                // A malformed stream may never expose a video pad to forward EOS.
                if (!deadline) deadline = g_get_monotonic_time() + RG_WAIT / GST_USECOND;
                if (g_get_monotonic_time() >= deadline) break;
            }
        }
    }
    // Interrupt a pending managed read before joining GStreamer's source task.
    if (g_atomic_int_compare_and_exchange(&input.state, READING, FAILED))
        read(context, NULL, 0);
    gst_element_set_state(pipeline, GST_STATE_NULL);
    gst_object_unref(bus);
    gst_object_unref(sink);
    gst_object_unref(source);
    gst_object_unref(pipeline);
    g_free(input.packed);
    return status;
}
