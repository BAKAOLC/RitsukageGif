#pragma once

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <vector>

namespace media::ts {
using ReadBytes = int (*)(void*, uint8_t*, int);
using Publish = int (*)(void*, const uint8_t*, double);

enum Codec { mpeg2 = 0x02, avc = 0x1b, hevc = 0x24 };
struct Frame {
    Codec codec = avc;
    int width = 0, height = 0;
    int64_t pts = 0, dts = 0;
    std::vector<uint8_t> vps, sps, pps, data;
    bool changed = true;
};

inline int field(const uint8_t* p, int mask) {
    return ((p[0] << 8) | p[1]) & mask;
}

// PSI sections can span packets. A pointer field may also finish the preceding section.
struct Table {
    uint8_t bytes[1024];
    int size = 0;

    template<class Parse>
    void feed(const uint8_t* p, int n, bool start, Parse parse) {
        if (start) {
            int skip = *p++;
            if (skip > --n) { size = 0; return; }
            if (size) append(p, skip, parse);
            size = 0;
            p += skip;
            n -= skip;
        } else if (!size) return;
        append(p, n, parse);
    }

    template<class Parse>
    void append(const uint8_t* p, int n, Parse parse) {
        while (n > 0 && (size || *p != 0xff)) {
            if (size < 3) {
                bytes[size++] = *p++;
                --n;
                if (size < 3) continue;
            }
            const int end = 3 + field(bytes + 1, 0xfff);
            if (end < 12 || end > int(sizeof(bytes))) { size = 0; return; }
            int count = std::min(end - size, n);
            std::memcpy(bytes + size, p, count);
            size += count;
            p += count;
            n -= count;
            if (size == end) {
                if (bytes[5] & 1) parse(bytes, end - 4);
                size = 0;
            }
        }
    }
};

template<class Decoder>
class Demuxer {
    Decoder& decoder;
    int program = -1, video = -1;
    int counters[3] = {-1, -1, -1};
    Table pat, pmt;
    uint8_t header[9 + 255];
    int used = 0, remaining = 0;
    std::vector<uint8_t> elementary;
    Frame frame;
    int64_t clock = -1, step = 3000;
    bool picture = false, key = false;

    void discard() {
        used = remaining = 0;
        elementary.clear();
        frame.changed = true;
    }

    void select(int pid, Codec codec) {
        if (video == pid && frame.codec == codec) return;
        discard();
        video = pid;
        counters[2] = -1;
        frame = {};
        frame.codec = codec;
        clock = -1;
    }

    void programs(const uint8_t* p, int n) {
        if (p[0] != 0) return;
        for (int pos = 8; pos + 4 <= n; pos += 4) {
            if (!field(p + pos, 0xffff)) continue;
            int pid = field(p + pos + 2, 0x1fff);
            if (program != pid) {
                program = pid;
                pmt.size = 0;
                counters[1] = -1;
                select(-1, avc);
            }
            return;
        }
    }

    void streams(const uint8_t* p, int n) {
        if (p[0] != 2 || n < 12) return;
        for (int i = 12 + field(p + 10, 0xfff); i + 5 <= n; i += 5 + field(p + i + 3, 0xfff)) {
            int type = p[i];
            if (type == avc || type == hevc || type == mpeg2) {
                select(field(p + i + 1, 0x1fff), Codec(type));
                return;
            }
        }
    }

    void emit() {
        if (picture && (!frame.changed || key)) {
            bool ready = frame.codec == mpeg2 ? frame.width && frame.height
                : !frame.sps.empty() && !frame.pps.empty() && (frame.codec == avc || !frame.vps.empty());
            if (ready) {
                decoder.submit(frame);
                frame.changed = false;
            }
        }
        if (picture) {
            frame.dts += step;
            frame.pts += step;
        }
        picture = key = false;
        frame.data.clear();
    }

    void unit(const uint8_t* p, size_t size) {
        bool h265 = frame.codec == hevc;
        bool mpeg = frame.codec == mpeg2;
        if (size < (h265 ? 3u : 2u)) return;
        int type = mpeg ? p[0] : h265 ? (p[0] >> 1) & 63 : p[0] & 31;
        bool slice = mpeg ? !type : h265 ? type < 32 : type >= 1 && type <= 5;
        bool first = slice && (mpeg || (p[h265 ? 2 : 1] & 0x80));
        bool boundary = mpeg ? type == 0xb3 || type == 0xb8
            : h265 ? type >= 32 && type <= 35 : type >= 7 && type <= 9;
        if (picture && (first || boundary)) emit();
        if (mpeg) {
            if (type == 0xb3 && size >= 4) {
                int width = (p[1] << 4) | (p[2] >> 4), height = field(p + 2, 0xfff);
                if (width != frame.width || height != frame.height) frame.changed = true;
                frame.width = width;
                frame.height = height;
            }
            if (slice && size >= 3 && (p[2] & 0x38) == 8) key = true;
            frame.data.insert(frame.data.end(), {0, 0, 1});
        } else {
            auto* parameter = h265 && type == 32 ? &frame.vps : type == (h265 ? 33 : 7) ? &frame.sps
                : type == (h265 ? 34 : 8) ? &frame.pps : nullptr;
            if (parameter) {
                if (size > 65535) throw std::invalid_argument("parameter set");
                if (parameter->size() != size || std::memcmp(parameter->data(), p, size)) {
                    parameter->assign(p, p + size);
                    frame.changed = true;
                }
                return;
            }
            if (type == (h265 ? 35 : 9)) return;
            if (h265 ? type >= 16 && type <= 21 : type == 5) key = true;
            frame.data.insert(frame.data.end(), {uint8_t(size >> 24), uint8_t(size >> 16),
                uint8_t(size >> 8), uint8_t(size)});
        }
        picture |= slice;
        frame.data.insert(frame.data.end(), p, p + size);
    }

    void flush() {
        // Keep Annex B data across untimed continuation PES packets.
        size_t begin = 0;
        for (size_t i = 2; i < elementary.size(); ++i) {
            if (elementary[i] != 1 || elementary[i - 1] || elementary[i - 2]) continue;
            size_t end = i - 2;
            if (frame.codec != mpeg2)
                while (end > begin && !elementary[end - 1]) --end;
            if (begin && end > begin) unit(elementary.data() + begin, end - begin);
            begin = i + 1;
            i += 2;
        }
        if (begin < elementary.size() && begin) unit(elementary.data() + begin, elementary.size() - begin);
        emit();
        elementary.clear();
    }

    static int64_t timestamp(const uint8_t* p, int64_t reference) {
        int64_t value = (int64_t(p[0] & 14) << 29) | (int64_t(p[1]) << 22) |
            ((p[2] & 254) << 14) | (p[3] << 7) | (p[4] >> 1);
        constexpr int64_t wrap = 1LL << 33;
        if (reference < 0) return value;
        int64_t delta = (value - reference) & (wrap - 1);
        return reference + (delta >= wrap / 2 ? delta - wrap : delta);
    }

    void payload(const uint8_t* p, int n, bool start) {
        if (start) {
            if (remaining > 0) discard();
            used = 0;
            remaining = -1;
        }
        if (!remaining) return;
        // A large adaptation field can split even the nine-byte fixed PES header.
        while (used < 9 || used < 9 + header[8]) {
            if (!n) return;
            header[used++] = *p++;
            --n;
            if (used < 9 || used < 9 + header[8]) continue;
            int length = field(header + 4, 0xffff);
            int flags = header[7] >> 6;
            if (header[0] || header[1] || header[2] != 1 || (length && length < used - 6) ||
                (flags >= 2 && header[8] < (flags == 3 ? 10 : 5))) {
                discard();
                return;
            }
            if (length) remaining = length - (used - 6);
            if (flags >= 2) {
                flush();
                auto dts = timestamp(header + (flags == 3 ? 14 : 9), clock);
                if (clock >= 0 && dts > clock && dts - clock <= 90000) step = dts - clock;
                frame.dts = clock = dts;
                frame.pts = timestamp(header + 9, dts);
            }
        }
        if (remaining >= 0) {
            n = std::min(n, remaining);
            remaining -= n;
        }
        if (elementary.size() + n > 16 * 1024 * 1024) throw std::invalid_argument("video access unit");
        elementary.insert(elementary.end(), p, p + n);
    }

    void packet(const uint8_t* p) {
        int pid = field(p + 1, 0x1fff);
        int index = pid == 0 ? 0 : pid == program ? 1 : pid == video ? 2 : -1;
        if (index < 0) return;
        int adaptation = (p[3] & 0x20) ? 1 + p[4] : 0;
        bool gap = adaptation > 1 && (p[5] & 0x80);
        int& previous = counters[index];
        bool hasPayload = p[3] & 0x10;
        int counter = p[3] & 15;
        if (!gap && (!hasPayload || counter == previous)) return;
        bool invalid = (p[1] & 0x80) || (p[3] & 0xc0) || adaptation >= 184;
        if (gap || invalid || (previous >= 0 && counter != ((previous + 1) & 15))) {
            if (index == 2) discard();
            else (index ? pmt : pat).size = 0;
        }
        previous = hasPayload ? counter : -1;
        if (!hasPayload || invalid) return;
        bool start = p[1] & 0x40;
        p += 4 + adaptation;
        int size = 184 - adaptation;
        if (index == 0) pat.feed(p, size, start, [this](auto data, int n) { programs(data, n); });
        else if (index == 1) pmt.feed(p, size, start, [this](auto data, int n) { streams(data, n); });
        else payload(p, size, start);
    }

public:
    explicit Demuxer(Decoder& target) : decoder(target) {}

    void run(void* context, ReadBytes read) {
        std::vector<uint8_t> input(65536 + 188);
        int saved = 0;
        for (;;) {
            int count = read(context, input.data() + saved, 65536);
            if (count < 0) throw std::runtime_error("read");
            if (!count) break;
            int pos = 0;
            saved += count;
            while (saved - pos >= 188) {
                if (input[pos] != 0x47) { ++pos; continue; }
                packet(input.data() + pos);
                pos += 188;
            }
            saved -= pos;
            std::memmove(input.data(), input.data() + pos, saved);
        }
        if (remaining <= 0) flush();
    }
};
}
