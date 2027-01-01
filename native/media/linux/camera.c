#include "media.h"
#include <gst/video/video.h>

typedef void (*AddCamera)(void *context, const char *id, const char *name);

typedef struct {
    GstElement *pipeline;
    GstAppSink *sink;
    GstBus *bus;
    GstSample *first;
    int width, height;
} Camera;

static gboolean video_node(const char *id)
{
    if (!id || !g_str_has_prefix(id, "/dev/video")) return FALSE;
    const char *number = id + sizeof("/dev/video") - 1;
    return *number && strspn(number, "0123456789") == strlen(number);
}

RG_API int rg_camera_list(AddCamera add, void *context)
{
    if (!add) return RG_INVALID;
    if (!gst_init_check(NULL, NULL, NULL)) return RG_UNSUPPORTED;
    GstElementFactory *factory = gst_element_factory_find("v4l2src");
    if (!factory) return RG_UNSUPPORTED;
    gst_object_unref(factory);

    // The V4L2 provider filters out non-capture and UVC metadata nodes.
    GstDeviceMonitor *monitor = gst_device_monitor_new();
    gst_device_monitor_set_show_all_devices(monitor, TRUE);
    if (!gst_device_monitor_add_filter(monitor, "Video/Source", NULL) || !gst_device_monitor_start(monitor)) {
        gst_object_unref(monitor);
        return RG_UNSUPPORTED;
    }
    GList *devices = gst_device_monitor_get_devices(monitor);
    gst_device_monitor_stop(monitor);
    gst_object_unref(monitor);
    for (GList *item = devices; item; item = item->next) {
        GstDevice *device = item->data;
        GstElement *source = gst_device_create_element(device, NULL);
        if (!source) continue;
        GstElementFactory *type = gst_element_get_factory(source);
        if (type && g_str_equal(GST_OBJECT_NAME(type), "v4l2src")) {
            char *id = NULL;
            g_object_get(source, "device", &id, NULL);
            if (video_node(id)) {
                char *name = gst_device_get_display_name(device);
                add(context, id, name && *name ? name : id);
                g_free(name);
            }
            g_free(id);
        }
        gst_object_unref(source);
    }
    g_list_free_full(devices, gst_object_unref);
    return 0;
}

static void first_camera(void *context, const char *id, const char *name)
{
    (void)name;
    char **choice = context;
    if (!*choice) *choice = g_strdup(id);
}

RG_API void rg_camera_close(void *handle)
{
    Camera *camera = handle;
    if (!camera) return;
    if (camera->first) gst_sample_unref(camera->first);
    gst_element_set_state(camera->pipeline, GST_STATE_NULL);
    gst_object_unref(camera->sink);
    gst_object_unref(camera->bus);
    gst_object_unref(camera->pipeline);
    g_free(camera);
}

static int pull(Camera *camera, int timeout_ms, GstSample **sample)
{
    *sample = gst_app_sink_try_pull_sample(camera->sink, (GstClockTime)timeout_ms * GST_MSECOND);
    GstMessage *message = gst_bus_pop_filtered(camera->bus, GST_MESSAGE_ERROR | GST_MESSAGE_EOS);
    if (message) {
        gst_message_unref(message);
        g_clear_pointer(sample, gst_sample_unref);
        return RG_FAILED;
    }
    if (*sample) return 0;
    return gst_app_sink_is_eos(camera->sink) ? RG_FAILED : 1;
}

static void prefer_preview_modes(GstElement *pipeline, GstElement *source)
{
    // Ask the opened device before restricting capture. Fixed-mode cameras
    // can still use their native resolution and scale after decoding.
    GstPad *pad = gst_element_get_static_pad(source, "src");
    GstElement *filter = gst_bin_get_by_name(GST_BIN(pipeline), "modes");
    const char *rates[] = { "30/1", "[1/1,30/1]" };
    for (guint i = 0; i < G_N_ELEMENTS(rates); ++i) {
        char *text = g_strdup_printf(
            "video/x-raw,width=(int)[1,1280],height=(int)[1,720],framerate=(fraction)%s;"
            "image/jpeg,width=(int)[1,1280],height=(int)[1,720],framerate=(fraction)%s", rates[i], rates[i]);
        GstCaps *preferred = gst_caps_from_string(text);
        g_free(text);
        GstCaps *caps = gst_pad_query_caps(pad, preferred);
        gst_caps_unref(preferred);
        gboolean usable = !gst_caps_is_empty(caps);
        if (usable) g_object_set(filter, "caps", caps, NULL);
        gst_caps_unref(caps);
        if (usable) break;
    }
    gst_object_unref(filter);
    gst_object_unref(pad);
}

RG_API int rg_camera_open(const char *id, void **handle, int *width, int *height)
{
    if (!handle || !width || !height) return RG_INVALID;
    *handle = NULL;
    if (!gst_init_check(NULL, NULL, NULL)) return RG_UNSUPPORTED;
    char *choice = NULL;
    if (!id || !*id) {
        int status = rg_camera_list(first_camera, &choice);
        if (status < 0) return status;
        if (!choice) return RG_UNSUPPORTED;
        id = choice;
    } else if (!video_node(id)) return RG_INVALID;

    GError *error = NULL;
    GstElement *pipeline = gst_parse_launch(
        "v4l2src name=camera ! capsfilter name=modes ! decodebin ! videorate drop-only=true max-rate=30 ! "
        "videoscale ! videoconvert ! video/x-raw,format=BGRA,width=(int)[1,1280],height=(int)[1,720],"
        "pixel-aspect-ratio=1/1 ! appsink name=output async=false sync=false max-buffers=1 drop=true "
        "enable-last-sample=false wait-on-eos=false", &error);
    if (error || !pipeline) {
        g_clear_error(&error);
        if (pipeline) gst_object_unref(pipeline);
        g_free(choice);
        return RG_UNSUPPORTED;
    }
    GstElement *source = gst_bin_get_by_name(GST_BIN(pipeline), "camera");
    g_object_set(source, "device", id, NULL);
    g_free(choice);
    Camera *camera = g_new0(Camera, 1);
    camera->pipeline = pipeline;
    camera->bus = gst_element_get_bus(pipeline);
    camera->sink = GST_APP_SINK(gst_bin_get_by_name(GST_BIN(pipeline), "output"));
    GstStateChangeReturn ready = gst_element_set_state(pipeline, GST_STATE_READY);
    if (ready != GST_STATE_CHANGE_FAILURE) prefer_preview_modes(pipeline, source);
    gst_object_unref(source);
    if (ready == GST_STATE_CHANGE_FAILURE ||
        gst_element_set_state(pipeline, GST_STATE_PLAYING) == GST_STATE_CHANGE_FAILURE) {
        rg_camera_close(camera);
        return RG_FAILED;
    }

    int status = pull(camera, 5000, &camera->first);
    GstVideoInfo info;
    if (status || !gst_video_info_from_caps(&info, gst_sample_get_caps(camera->first)) ||
        GST_VIDEO_INFO_FORMAT(&info) != GST_VIDEO_FORMAT_BGRA) {
        rg_camera_close(camera);
        return status == 1 ? RG_TIMEOUT : RG_FAILED;
    }
    *width = camera->width = info.width;
    *height = camera->height = info.height;
    *handle = camera;
    return 0;
}

RG_API int rg_camera_frame(void *handle, unsigned char *bgra, int timeout_ms)
{
    Camera *camera = handle;
    if (!camera || !bgra || timeout_ms < 0) return RG_INVALID;
    GstSample *sample = camera->first;
    camera->first = NULL;
    if (!sample) {
        int status = pull(camera, timeout_ms, &sample);
        if (status) return status;
    }
    GstVideoInfo info;
    GstVideoFrame frame;
    if (!gst_video_info_from_caps(&info, gst_sample_get_caps(sample)) ||
        info.width != camera->width || info.height != camera->height ||
        GST_VIDEO_INFO_FORMAT(&info) != GST_VIDEO_FORMAT_BGRA ||
        !gst_video_frame_map(&frame, &info, gst_sample_get_buffer(sample), GST_MAP_READ)) {
        gst_sample_unref(sample);
        return RG_FAILED;
    }
    const unsigned char *pixels = GST_VIDEO_FRAME_PLANE_DATA(&frame, 0);
    int pitch = GST_VIDEO_FRAME_PLANE_STRIDE(&frame, 0);
    int row = info.width * 4;
    if (pitch == row) memcpy(bgra, pixels, (gsize)row * info.height);
    else {
        for (int y = 0; y < info.height; ++y)
            memcpy(bgra + y * row, pixels + (gssize)y * pitch, row);
    }
    gst_video_frame_unmap(&frame);
    gst_sample_unref(sample);
    return 0;
}
