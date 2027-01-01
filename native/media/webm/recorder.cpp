#include "../writer.h"
#ifdef _WIN32
#include "../media.h"
#endif
#include "../nv12.h"
#include <opus.h>
#include <vpx/vp8cx.h>
#include <vpx/vpx_encoder.h>
#include <array>
#include <cstring>
#include <fstream>
#include <map>
#include <memory>
#include <stdexcept>
#include <vector>

namespace media::webm {
using Bytes = std::vector<uint8_t>;
constexpr int frequency = 48000;
constexpr int packetFrames = 960;

static void require(bool ok) {
    if (!ok) throw std::runtime_error("WebM");
}

static int64_t ns(int64_t frames) {
    return frames / frequency * 1'000'000'000 + (frames % frequency * 1'000'000'000 + 24000) / frequency;
}

// The segment header is patched once, after the last key-frame cue is written.
struct Elements : Bytes {
    void big(uint64_t value, unsigned width) {
        for (unsigned i = width; i; --i) push_back(uint8_t(value >> (8*(i-1))));
    }
    void tag(uint32_t id, size_t length) {
        big(id, id < 256 ? 1 : id < 65536 ? 2 : id < 16777216 ? 3 : 4);
        unsigned n = 1;
        while (length >= (uint64_t(1) << (7*n))-1) ++n;
        big(length | (uint64_t(1) << (7*n)), n);
    }
    void number(uint32_t id, uint64_t value, unsigned width = 1) {
        while (width < 8 && value >> (8*width)) ++width;
        tag(id,width);
        big(value,width);
    }
    void real(uint32_t id, double value) {
        uint64_t bits;
        std::memcpy(&bits,&value,8);
        number(id,bits,8);
    }
    void text(uint32_t id, std::string_view value) {
        tag(id,value.size());
        insert(end(),value.begin(),value.end());
    }
    void element(uint32_t id, const Bytes& value) {
        tag(id,value.size());
        insert(end(),value.begin(),value.end());
    }
    void open(uint32_t id) {
        big(id,4);
        big(0x01ffffffffffffff,8);
    }
};

struct Audio {
    std::unique_ptr<OpusEncoder, decltype(&opus_encoder_destroy)> codec{nullptr,opus_encoder_destroy};
    std::array<float,packetFrames*2> pcm{};
    int delay = 0;
    int64_t received = 0;
    int64_t encoded = 0;
    int pending = 0;

    Audio() {
        int status = 0;
        codec.reset(opus_encoder_create(frequency,2,OPUS_APPLICATION_AUDIO,&status));
        require(status == OPUS_OK &&
            opus_encoder_ctl(codec.get(), OPUS_SET_BITRATE(160000)) == OPUS_OK &&
            opus_encoder_ctl(codec.get(), OPUS_SET_COMPLEXITY(5)) == OPUS_OK &&
            opus_encoder_ctl(codec.get(), OPUS_GET_LOOKAHEAD(&delay)) == OPUS_OK);
    }

    Elements entry(int id) const {
        Elements track,format;
        track.number(0xd7,id);
        track.number(0x73c5,id);
        track.number(0x83,2);
        track.number(0x88,id == 2);
        track.number(0x9c,0);
        track.text(0x86,"A_OPUS");
        track.element(0x63a2,{'O','p','u','s','H','e','a','d',1,2,uint8_t(delay),uint8_t(delay>>8),
            0x80,0xbb,0,0,0,0,0});
        track.number(0x56aa,ns(delay));
        track.number(0x56bb,80'000'000);
        format.real(0xb5,frequency);
        format.number(0x9f,2);
        track.element(0xe1,format);
        return track;
    }
};

class Mux {
    std::ofstream file;
    Elements cues,buffer;
    int64_t segment = 0, durationOffset = 0, cluster = -1, clusterOffset = 0;

    void emit(const Bytes& data) {
        file.write(reinterpret_cast<const char*>(data.data()),std::streamsize(data.size()));
    }

    void closeElement(int64_t start, int64_t end) {
        file.seekp(start-8);
        buffer.clear();
        buffer.big((uint64_t(1)<<56) | uint64_t(end-start),8);
        emit(buffer);
        buffer.clear();
    }

    void closeCluster() {
        if (cluster < 0) return;
        int64_t end = file.tellp();
        closeElement(clusterOffset,end);
        file.seekp(end);
    }

    static Elements seekHead(int64_t position) {
        Elements target,seek,head;
        target.number(0x53ab,0x1c53bb6b);
        target.number(0x53ac,position,8);
        seek.element(0x4dbb,target);
        head.element(0x114d9b74,seek);
        return head;
    }

    void cue(int64_t timestamp) {
        Elements position,point;
        position.number(0xf7,1);
        position.number(0xf1,int64_t(file.tellp())-segment);
        point.number(0xb3,timestamp);
        point.element(0xb7,position);
        cues.element(0xbb,point);
    }

public:
    Mux(const char* path, int w, int h, int fps, const std::vector<Audio>& audio) {
        file.exceptions(std::ios::failbit | std::ios::badbit);
#ifdef _WIN32
        file.open(pathFromUtf8(path).c_str(),std::ios::binary);
#else
        file.open(path,std::ios::binary);
#endif
        Elements ebml,header;
        ebml.number(0x4286,1);
        ebml.number(0x42f7,1);
        ebml.number(0x42f2,4);
        ebml.number(0x42f3,8);
        ebml.text(0x4282,"webm");
        ebml.number(0x4287,4);
        ebml.number(0x4285,2);
        header.element(0x1a45dfa3,ebml);
        header.open(0x18538067);
        emit(header);
        segment = file.tellp();
        emit(seekHead(0));

        Elements info;
        info.number(0x2ad7b1,1'000'000);
        info.text(0x4d80,"RitsukageGif");
        info.text(0x5741,"RitsukageGif");
        info.real(0x4489,0);
        buffer.element(0x1549a966,info);
        emit(buffer);
        durationOffset = int64_t(file.tellp())-8;
        buffer.clear();

        Elements color,video,track,tracks;
        color.number(0x55b1,1); // BT.709, studio range
        color.number(0x55b9,1);
        color.number(0x55ba,1);
        color.number(0x55bb,1);
        video.number(0xb0,w);
        video.number(0xba,h);
        video.element(0x55b0,color);
        track.number(0xd7,1);
        track.number(0x73c5,1);
        track.number(0x83,1);
        track.number(0x9c,0);
        track.number(0x23e383,(1'000'000'000+fps/2)/fps);
        track.text(0x86,"V_VP9");
        track.element(0xe0,video);
        tracks.element(0xae,track);
        for (int i = 0; i < int(audio.size()); ++i) tracks.element(0xae,audio[i].entry(i+2));
        buffer.element(0x1654ae6b,tracks);
        emit(buffer);
    }

    void packet(int id, int64_t ms, bool key, const void* bytes, size_t length, int64_t padding = 0) {
        buffer.clear();
        bool index = id == 1 && key;
        if (index || cluster < 0 || ms-cluster > 30000) {
            closeCluster();
            if (index) cue(ms);
            cluster = ms;
            buffer.open(0x1f43b675);
            clusterOffset = int64_t(file.tellp()) + int64_t(buffer.size());
            buffer.number(0xe7,ms);
        }
        if (padding) {
            Elements block,group;
            block.push_back(uint8_t(id|0x80));
            block.big(ms-cluster,2);
            block.push_back(0);
            auto begin = static_cast<const uint8_t*>(bytes);
            block.insert(block.end(),begin,begin+length);
            group.element(0xa1,block);
            group.number(0x75a2,padding,8);
            buffer.element(0xa0,group);
            emit(buffer);
        } else {
            buffer.tag(0xa3,length+4);
            buffer.push_back(uint8_t(id|0x80));
            buffer.big(ms-cluster,2);
            buffer.push_back(key ? 0x80 : 0);
            emit(buffer);
            file.write(static_cast<const char*>(bytes),std::streamsize(length));
        }
    }

    void finish(double milliseconds) {
        closeCluster();
        int64_t offset = file.tellp();
        buffer.clear();
        buffer.element(0x1c53bb6b,cues);
        emit(buffer);
        closeElement(segment,file.tellp());
        emit(seekHead(offset-segment));
        file.seekp(durationOffset-3);
        buffer.clear();
        buffer.real(0x4489,milliseconds);
        emit(buffer);
        file.close();
    }
};

struct Video {
    vpx_codec_ctx_t context{};
    vpx_image_t image{};
    Bytes pixels;

    Video(int w, int h, int fps, int quality) : pixels(size_t(w)*h*3/2) {
        require(vpx_img_wrap(&image,VPX_IMG_FMT_NV12,w,h,1,pixels.data()) != nullptr);
        auto codec = vpx_codec_vp9_cx();
        vpx_codec_enc_cfg_t cfg{};
        require(vpx_codec_enc_config_default(codec,&cfg,0) == VPX_CODEC_OK);
        cfg.g_w = w;
        cfg.g_h = h;
        cfg.g_threads = w >= 1280 ? 4 : 2;
        cfg.g_lag_in_frames = 0;
        cfg.g_timebase = {1,fps};
        cfg.rc_end_usage = VPX_CBR;
        int64_t bitrate = int64_t(w)*h*fps*(1875+quality*quality)/60000;
        cfg.rc_target_bitrate = unsigned(std::clamp<int64_t>(bitrate/1000,250,70000));
        cfg.rc_min_quantizer = 4;
        cfg.rc_max_quantizer = 60;
        cfg.kf_max_dist = fps*2;
        require(vpx_codec_enc_init(&context,codec,&cfg,0) == VPX_CODEC_OK);
    }

    void tune() {
        require(vpx_codec_control(&context,VP8E_SET_CPUUSED,6) == VPX_CODEC_OK);
        require(vpx_codec_control(&context,VP9E_SET_ROW_MT,1u) == VPX_CODEC_OK);
        require(vpx_codec_control(&context,VP9E_SET_TUNE_CONTENT,VP9E_CONTENT_SCREEN) == VPX_CODEC_OK);
        require(vpx_codec_control(&context,VP9E_SET_COLOR_SPACE,VPX_CS_BT_709) == VPX_CODEC_OK);
    }

    ~Video() { vpx_codec_destroy(&context); }
};

struct Packet {
    Bytes data;
    bool key;
};

class Recorder final : public Output {
    int width, height, fps;
    Video video;
    std::vector<Audio> audio;
    Mux mux;
    int64_t frames = 0;
    bool finished = false;
    std::multimap<std::pair<int64_t,int>,Packet> queue;

    void encode(vpx_image_t* image, int64_t index) {
        require(vpx_codec_encode(&video.context,image,index,1,0,VPX_DL_REALTIME) == VPX_CODEC_OK);
        vpx_codec_iter_t iter = nullptr;
        while (auto packet = vpx_codec_get_cx_data(&video.context,&iter)) {
            if (packet->kind != VPX_CODEC_CX_FRAME_PKT) continue;
            auto& frame = packet->data.frame;
            auto timestamp = (frame.pts*1000+fps/2)/fps;
            bool key = (frame.flags & VPX_FRAME_IS_KEY) != 0;
            auto bytes = static_cast<const uint8_t*>(frame.buf);
            if (audio.empty()) mux.packet(1,timestamp,key,bytes,frame.sz);
            else queue.emplace(std::make_pair(timestamp,1),Packet{{bytes,bytes+frame.sz},key});
        }
    }

    void feed(int track, const float* input, int64_t count) {
        Audio& a = audio[track];
        while (count > 0) {
            int n = int(std::min<int64_t>(count,packetFrames-a.pending));
            auto dest = a.pcm.data()+a.pending*2;
            if (input) {
                std::copy_n(input,n*2,dest);
                input += n*2;
            } else std::fill_n(dest,n*2,0.f);
            count -= n;
            a.pending += n;
            if (a.pending != packetFrames) continue;
            std::array<uint8_t,4000> packet;
            int size = opus_encode_float(a.codec.get(),a.pcm.data(),packetFrames,packet.data(),int(packet.size()));
            require(size > 0);
            queue.emplace(std::make_pair(a.encoded/48,track+2),Packet{{packet.data(),packet.data()+size},true});
            a.encoded += packetFrames;
            a.pending = 0;
        }
    }

    void drain() {
        int64_t limit = frames*1000/fps;
        for (const auto& a : audio) limit = std::min(limit,a.encoded/48);
        while (!queue.empty()) {
            auto it = queue.begin();
            auto [ms,id] = it->first;
            if (!finished && ms >= limit) break;
            auto& packet = it->second;
            int64_t padding = 0;
            if (finished && id != 1) {
                auto end = frames*frequency/fps+audio[id-2].delay;
                if (ms*48 >= end) {
                    queue.erase(it);
                    continue;
                }
                if (ms*48+packetFrames > end) padding = ns(ms*48+packetFrames-end);
            }
            mux.packet(id,ms,packet.key,packet.data.data(),packet.data.size(),padding);
            queue.erase(it);
        }
    }

public:
    Recorder(const char* path, int w, int h, int frequencyHz, int quality, int tracks)
        : width(w), height(h), fps(frequencyHz), video((w+1)&~1,(h+1)&~1,fps,quality),
          audio(tracks), mux(path,(w+1)&~1,(h+1)&~1,fps,audio) {
        video.tune();
    }

    void writeVideo(const void* pixels, int bytes, int64_t index) override {
        require(!finished && index >= frames && pixels && bytes >= width*height*4);
        toNv12(static_cast<const uint8_t*>(pixels),width,height,video.pixels.data());
        encode(&video.image,index);
        frames = index+1;
        // A silent loopback device can stop producing callbacks indefinitely.
        // Limit the interleave queue to half a second of compressed pictures.
        for (int i = 0; i < int(audio.size()); ++i) {
            auto& a = audio[i];
            feed(i,nullptr,frames*frequency/fps-frequency/2-a.encoded-a.pending);
        }
        drain();
    }

    void writeAudio(int track, const float* stereo, int samples) override {
        require(!finished && size_t(track) < audio.size() && stereo && samples > 0 && !(samples & 1));
        auto& a = audio[track];
        int64_t skipped = std::min<int64_t>(samples/2,a.encoded+a.pending-a.received);
        a.received += samples/2;
        feed(track,stereo+skipped*2,samples/2-skipped);
        drain();
    }

    void finish() override {
        require(!finished && frames);
        finished = true;
        encode(nullptr,frames);
        for (int i = 0; i < int(audio.size()); ++i) {
            auto& a = audio[i];
            auto end = frames*frequency/fps + a.delay;
            auto rounded = (end+packetFrames-1)/packetFrames*packetFrames;
            feed(i,nullptr,rounded-a.encoded-a.pending);
        }
        drain();
        mux.finish(double(frames)*1000/fps);
    }
};
}

namespace media {
Output* openWebM(const char* path, int w, int h, int fps, int quality, int tracks) {
    return new webm::Recorder(path,w,h,fps,quality,tracks);
}
}
