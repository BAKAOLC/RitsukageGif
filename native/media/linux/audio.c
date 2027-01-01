#include "media.h"
#include <math.h>

typedef struct {
    RgStream stream;
    GstSample *sample;
    GstMapInfo data;
    guint64 first, end;
    float gain;
    gboolean eos;
} AudioTrack;

typedef struct {
    AudioTrack tracks[RG_MAX_TRACKS];
    int count;
    guint64 cursor, length;
} AudioReader;

static void release_sample(AudioTrack *track)
{
    if (!track->sample) return;
    gst_buffer_unmap(gst_sample_get_buffer(track->sample), &track->data);
    gst_sample_unref(track->sample);
    track->sample = NULL;
}

void rg_audio_close(void *handle)
{
    AudioReader *reader = handle;
    if (!reader) return;
    for (int i = 0; i < reader->count; ++i) {
        release_sample(&reader->tracks[i]);
        rg_stream_clear(&reader->tracks[i].stream);
    }
    g_free(reader);
}

static int next_sample(AudioTrack *track)
{
    release_sample(track);
    GstSample *sample;
    int status = rg_stream_next(&track->stream, &sample);
    if (status < 0) return status;
    if (!sample) {
        track->eos = TRUE;
        return 0;
    }
    GstBuffer *buffer = gst_sample_get_buffer(sample);
    if (!gst_buffer_map(buffer, &track->data, GST_MAP_READ)) {
        gst_sample_unref(sample);
        return RG_FAILED;
    }
    track->sample = sample;
    if (track->data.size % (2 * sizeof(float))) return RG_FAILED;

    // Running time includes the seek origin and tempo. Keep real gaps between
    // tracks but avoid introducing holes from the millisecond WebM time base.
    GstClockTime pts = GST_BUFFER_PTS(buffer);
    const GstSegment *segment = gst_sample_get_segment(sample);
    GstClockTime time = segment && GST_CLOCK_TIME_IS_VALID(pts) ?
        gst_segment_to_running_time(segment, GST_FORMAT_TIME, pts) : GST_CLOCK_TIME_NONE;
    guint64 first = GST_CLOCK_TIME_IS_VALID(time) ?
        gst_util_uint64_scale_round(time, RG_RATE, GST_SECOND) : track->end;
    guint64 gap = first > track->end ? first - track->end : track->end - first;
    track->first = gap <= RG_RATE / 1000 ? track->end : first;
    track->end = track->first + track->data.size / (2 * sizeof(float));
    return 0;
}

int rg_audio_open(const char *path, int64_t start_ms, int64_t end_ms, double speed,
                  const float *gains, int tracks, void **handle)
{
    if (!handle || !path || !*path || !gains || tracks < 1 || tracks > RG_MAX_TRACKS ||
        start_ms < 0 || end_ms <= start_ms || !isfinite(speed) || speed <= 0)
        return RG_INVALID;
    *handle = NULL;
    AudioReader *reader = g_new0(AudioReader, 1);
    reader->length = (guint64)llround((end_ms - start_ms) * (RG_RATE / 1000.0) / speed);
    for (int i = 0; i < tracks; ++i) {
        if (gains[i] == 0) continue;
        AudioTrack *track = &reader->tracks[reader->count++];
        track->gain = gains[i];
        int status = rg_stream_open(&track->stream, path, i, speed);
        if (status == 0) {
            GstElement *player = track->stream.player;
            if (!gst_element_seek(player, speed, GST_FORMAT_TIME, GST_SEEK_FLAG_FLUSH | GST_SEEK_FLAG_ACCURATE,
                                  GST_SEEK_TYPE_SET, start_ms * GST_MSECOND, GST_SEEK_TYPE_SET, end_ms * GST_MSECOND) ||
                gst_element_set_state(player, GST_STATE_PLAYING) == GST_STATE_CHANGE_FAILURE)
                status = RG_FAILED;
        }
        if (status == 0) status = next_sample(track);
        if (status < 0) {
            rg_audio_close(reader);
            return status;
        }
    }
    *handle = reader;
    return 0;
}

static int mix(AudioTrack *track, float *stereo, guint64 start, guint64 end)
{
    while (!track->eos) {
        if (track->first >= end) break;
        if (track->end > start) {
            guint64 from = MAX(start, track->first);
            guint64 to = MIN(end, track->end);
            const float *source = (const float *)track->data.data + 2 * (from - track->first);
            float *output = stereo + 2 * (from - start);
            for (guint64 i = 0; i < 2 * (to - from); ++i) output[i] += source[i] * track->gain;
            if (to == end) break;
        }
        int status = next_sample(track);
        if (status < 0) return status;
    }
    return 0;
}

int rg_audio_read(void *handle, float *stereo, int capacity, int *frames_read)
{
    AudioReader *reader = handle;
    if (!reader || !stereo || capacity < 0 || !frames_read) return RG_INVALID;
    *frames_read = 0;
    guint64 count = MIN(reader->length - reader->cursor, (guint64)capacity);
    if (!count) return 0;
    memset(stereo, 0, count * 2 * sizeof(float));
    for (int i = 0; i < reader->count; ++i) {
        int status = mix(&reader->tracks[i], stereo, reader->cursor, reader->cursor + count);
        if (status < 0) return status;
    }
    for (guint64 i = 0; i < count * 2; ++i) stereo[i] = CLAMP(stereo[i], -1.0f, 1.0f);
    reader->cursor += count;
    *frames_read = (int)count;
    return 0;
}
