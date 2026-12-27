using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

/// <summary>
/// Pixel sort filter effect using a GPU compute scanline sort and fullscreen gather pass.
/// Three passes regardless of image size: Dispatch (compute indirect workgroup counts) →
/// Sort (compute per-scanline segmented sort in shared memory with an image-backed fallback for
/// scanlines wider than shared memory) → Gather (fullscreen RGB gather preserving destination alpha).
/// With a flow, Runs (compute) comes before Sort and lets the runs of sortable pixels at the edges of the picture take in
/// the transparency next to them, and Flow (fullscreen) replaces Gather and stretches each sorted run out over it.
/// </summary>
[Display(Name = nameof(GraphicsStrings.PixelSortEffect), ResourceType = typeof(GraphicsStrings))]
public sealed partial class PixelSortEffect : FilterEffect
{
    private const string DispatchShaderSource = """
        #version 450

        layout(local_size_x = 1, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0) uniform sampler2D srcTexture;
        layout(set = 0, binding = 1, std430) writeonly buffer DispatchArgs {
            uint x;
            uint y;
            uint z;
        } dispatchArgs;

        layout(constant_id = 0) const int sortDir = 0;

        void main() {
            ivec2 size = textureSize(srcTexture, 0);
            int lineCount = (sortDir == 0) ? size.y : size.x;
            dispatchArgs.x = uint(max(0, lineCount));
            dispatchArgs.y = 1u;
            dispatchArgs.z = 1u;
        }
        """;

    private const string SortKeyFunctions = """
        float hue(vec4 c) {
            float cMax = max(c.r, max(c.g, c.b));
            float cMin = min(c.r, min(c.g, c.b));
            float delta = cMax - cMin;
            if (delta < 1e-5) return 0.0;
            float h;
            if (cMax == c.r)      h = mod((c.g - c.b) / delta, 6.0);
            else if (cMax == c.g) h = (c.b - c.r) / delta + 2.0;
            else                  h = (c.r - c.g) / delta + 4.0;
            return h / 6.0;
        }

        float saturation(vec4 c) {
            float cMax = max(c.r, max(c.g, c.b));
            float cMin = min(c.r, min(c.g, c.b));
            return (cMax < 1e-5) ? 0.0 : (cMax - cMin) / cMax;
        }

        float computeKey(vec4 c) {
            if      (sortKeyType == 1) return hue(c);
            else if (sortKeyType == 2) return saturation(c);
            else if (sortKeyType == 3) return c.r;
            else if (sortKeyType == 4) return c.g;
            else if (sortKeyType == 5) return c.b;
            return dot(c.rgb, vec3(0.2126, 0.7152, 0.0722));
        }
        """;

    // The runs image has a texel per source pixel. Its low half points to the run a pixel belongs to: the position of the
    // run's first pixel, plus one. Its high half points to a pixel whose alpha carries on over this one, or is 0.
    // A pointer to its own run would tell nothing in the first pixel of a run (START) and in the second one. The first
    // holds where the run ends instead, and the second holds how many pixels the run sorts. The high half of the first
    // and of the last pixel points to the pixel whose alpha flows out past that end.
    private const string RunTexels = """
        const uint FIELD = 0x7FFFu;
        const uint START = 0x8000u;
        // Not sorted, but between pixels of a run that are.
        const uint INSIDE = 0x80000000u;
        // Past the end of a run, where it flows.
        const uint OUTSIDE = 0x80008000u;

        uint kindOf(uint texel) {
            return texel & OUTSIDE;
        }

        // A position the high half points to, or -1.
        int carrierOf(uint texel) {
            return int((texel >> 16) & FIELD) - 1;
        }
        """;

    // How far each scanline flows. The scanlines form bands, and each band has a random length of its own.
    private const string FlowFunctions = """
        layout(push_constant) uniform PushConstants {
            float thresholdMin;
            float thresholdMax;
            float lengthToEnd;
            float lengthToStart;
            float variation;
            float bandThickness;
            float smoothness;
            float decay;
            int seed;
        } pc;

        const float TRANSPARENT = 1.0 / 255.0;

        uint hash(uint value) {
            uint state = value * 747796405u + 2891336453u;
            uint word = ((state >> ((state >> 28) + 4u)) ^ state) * 277803737u;
            return (word >> 22) ^ word;
        }

        float random(int index, uint stream) {
            return float(hash(uint(index) + hash(uint(pc.seed) * 2u + stream)) >> 8) / 16777216.0;
        }

        // In bands. Off the middle, so that the bands are not equally thick.
        float bandCenter(int index) {
            return float(index) + 0.5 + (random(index, 0u) - 0.5) * 0.8;
        }

        // The share of the full length that a scanline flows, by its logical distance from the edge of the source.
        float flowShare(float across) {
            float position = across / pc.bandThickness;
            int index = int(floor(position));
            if (position < bandCenter(index)) {
                index--;
            }
            float center = bandCenter(index);
            float blend = (position - center) / (bandCenter(index + 1) - center);
            blend = clamp((blend - 0.5) / max(pc.smoothness, 1e-4) + 0.5, 0.0, 1.0);
            float share = mix(random(index, 1u), random(index + 1, 1u), blend);
            // Squared for many short lines and a few long ones.
            return mix(1.0, share * share, pc.variation);
        }
        """;

    private const string SortShaderSource = $$"""
        #version 450

        layout(local_size_x = 128, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0) uniform sampler2D srcTexture;
        layout(set = 0, binding = 1, r32ui) coherent uniform uimage2D indexImage;

        layout(constant_id = 0) const int sortKeyType = 0;
        layout(constant_id = 1) const int sortDir = 0;
        layout(constant_id = 2) const int ascending = 1;

        layout(push_constant) uniform PushConstants {
            float thresholdMin;
            float thresholdMax;
        } pc;

        #ifdef FLOW
        layout(set = 0, binding = 2) uniform usampler2D runTexture;

        {{RunTexels}}
        #endif

        const int WG_SIZE = 128;
        const int MAX_SHARED = 4032;
        const int SMALL_LIMIT = 64;
        const int MAX_LARGE_SEGMENTS = 62;

        // 4032*4 + 62*4 + 4 + 4 = 16,384 bytes (fits within Vulkan 1.0 guaranteed minimum maxComputeSharedMemorySize).
        shared uint s_data[MAX_SHARED];
        shared uint s_largeStarts[MAX_LARGE_SEGMENTS];
        shared uint s_largeCount;
        shared int s_segBound;

        {{SortKeyFunctions}}

        bool comesAfter(uint a, uint b) {
            return (ascending == 1) ? (a > b) : (a < b);
        }

        // Packs (half-float encoded key << 16) | originalIndex into a single non-zero uint for sortable pixels,
        // or 0u for anchor pixels. Positive IEEE 754 binary16 bit patterns preserve numeric order, and placing
        // originalIndex in the low 16 bits preserves stable tie-breaking (and exact reversal when descending).
        uint packPixel(ivec2 coord, int idx) {
            vec4 color = texelFetch(srcTexture, coord, 0);
        #ifdef FLOW
            // The runs pass has already compared with the thresholds.
            uint run = texelFetch(runTexture, coord, 0).r;
            if (run == 0u || kindOf(run) == OUTSIDE) {
                return 0u;
            }
            if (kindOf(run) == INSIDE) {
                // Goes behind every pixel of the run that is sorted.
                return (((ascending == 1) ? 0xFFFFu : 1u) << 16) | uint(idx);
            }
            float key = computeKey(vec4(color.rgb / color.a, 1.0));
        #else
            float key = computeKey(color);
            if (!(key >= pc.thresholdMin && key <= pc.thresholdMax)) {
                return 0u;
            }
        #endif
            float encodedKey = max(1.0 / 255.0, key * 0.998 + 0.001);
            uint halfBits = packHalf2x16(vec2(encodedKey, 0.0)) & 0xFFFFu;
            return (halfBits << 16) | (uint(idx) & 0xFFFFu);
        }

        void shellSortShared(int segStart, int segLen) {
            const int gaps[4] = int[4](23, 9, 4, 1);
            for (int g = 0; g < 4; g++) {
                int gap = gaps[g];
                if (gap >= segLen) continue;
                for (int i = gap; i < segLen; i++) {
                    uint temp = s_data[segStart + i];
                    int j = i;
                    while (j >= gap && comesAfter(s_data[segStart + j - gap], temp)) {
                        s_data[segStart + j] = s_data[segStart + j - gap];
                        j -= gap;
                    }
                    s_data[segStart + j] = temp;
                }
            }
        }

        // Batcher's odd-even mergesort works directly on arbitrary segment lengths without power-of-2 padding.
        void oddEvenMergeSortShared(int segStart, int segLen) {
            int tid = int(gl_LocalInvocationID.x);
            for (int p = 1; p < segLen; p <<= 1) {
                int blockMask = ~(2 * p - 1);
                for (int k = p; k >= 1; k >>= 1) {
                    int jStart = (k == p) ? 0 : k;
                    int lowMask = k - 1;
                    for (int t = tid; ; t += WG_SIZE) {
                        int low = t & lowMask;
                        int u = ((t - low) << 1) | low;
                        int a = jStart + u;
                        int b = a + k;
                        if (b >= segLen) break;
                        if ((a & blockMask) == (b & blockMask)) {
                            int ia = segStart + a;
                            int ib = segStart + b;
                            uint va = s_data[ia];
                            uint vb = s_data[ib];
                            if (comesAfter(va, vb)) {
                                s_data[ia] = vb;
                                s_data[ib] = va;
                            }
                        }
                    }
                    barrier();
                }
            }
        }

        void oddEvenMergeSortImage(int segStart, int segLen, int lineIdx) {
            int tid = int(gl_LocalInvocationID.x);
            for (int p = 1; p < segLen; p <<= 1) {
                int blockMask = ~(2 * p - 1);
                for (int k = p; k >= 1; k >>= 1) {
                    int jStart = (k == p) ? 0 : k;
                    int lowMask = k - 1;
                    for (int t = tid; ; t += WG_SIZE) {
                        int low = t & lowMask;
                        int u = ((t - low) << 1) | low;
                        int a = jStart + u;
                        int b = a + k;
                        if (b >= segLen) break;
                        if ((a & blockMask) == (b & blockMask)) {
                            int pa = segStart + a;
                            int pb = segStart + b;
                            ivec2 ca = (sortDir == 0) ? ivec2(pa, lineIdx) : ivec2(lineIdx, pa);
                            ivec2 cb = (sortDir == 0) ? ivec2(pb, lineIdx) : ivec2(lineIdx, pb);
                            uint va = imageLoad(indexImage, ca).r;
                            uint vb = imageLoad(indexImage, cb).r;
                            if (comesAfter(va, vb)) {
                                imageStore(indexImage, ca, uvec4(vb, 0u, 0u, 0u));
                                imageStore(indexImage, cb, uvec4(va, 0u, 0u, 0u));
                            }
                        }
                    }
                    memoryBarrierImage();
                    barrier();
                }
            }
        }

        // Returns the first position at or after `from` whose pixel is sortable (or an anchor), or lineLen when there is
        // none. The workgroup checks WG_SIZE pixels at a time, so a search ends at the tile that holds the match.
        int findInImage(int from, int lineLen, int lineIdx, bool sortable) {
            int tid = int(gl_LocalInvocationID.x);
            if (tid == 0) {
                s_segBound = lineLen;
            }
            barrier();
            int bound = lineLen;
            for (int tile = from; tile < lineLen && bound == lineLen; tile += WG_SIZE) {
                int pos = tile + tid;
                if (pos < lineLen) {
                    ivec2 coord = (sortDir == 0) ? ivec2(pos, lineIdx) : ivec2(lineIdx, pos);
                    if ((imageLoad(indexImage, coord).r != 0u) == sortable) {
                        atomicMin(s_segBound, pos);
                    }
                }
                barrier();
                bound = s_segBound;
                // The next tile or search writes s_segBound, which must wait until every invocation has read it.
                barrier();
            }
            return bound;
        }

        void main() {
            ivec2 size = textureSize(srcTexture, 0);
            int lineCount = (sortDir == 0) ? size.y : size.x;
            int lineLen   = (sortDir == 0) ? size.x : size.y;
            int lineIdx   = int(gl_WorkGroupID.x);
            int tid       = int(gl_LocalInvocationID.x);

            if (lineIdx >= lineCount || lineLen <= 0) {
                return;
            }

            if (lineLen <= MAX_SHARED) {
                if (tid == 0) {
                    s_largeCount = 0u;
                }
                for (int i = tid; i < lineLen; i += WG_SIZE) {
                    ivec2 coord = (sortDir == 0) ? ivec2(i, lineIdx) : ivec2(lineIdx, i);
                    s_data[i] = packPixel(coord, i);
                }
                barrier();

                // Phase 1: detect segments in contiguous chunks (read-only on s_data).
                // Consecutive starts of length >= 2 are at least 3 pixels apart, so a chunk of <= 32
                // pixels contains at most 11 small segments of length >= 2.
                int chunkSize = (lineLen + WG_SIZE - 1) / WG_SIZE;
                int cStart = tid * chunkSize;
                int cEnd = min(lineLen, cStart + chunkSize);
                uint mySmall[11];
                int mySmallCount = 0;
                int i = cStart;
                while (i < cEnd) {
                    if (s_data[i] != 0u && (i == 0 || s_data[i - 1] == 0u)) {
                        int end = i;
                        int limit = min(lineLen - 1, i + SMALL_LIMIT - 1);
                        while (end < limit && s_data[end + 1] != 0u) {
                            end++;
                        }
                        int len = end - i + 1;
                        bool isSmall = (end == lineLen - 1 || s_data[end + 1] == 0u);
                        if (isSmall) {
                            if (len >= 2) {
                                mySmall[mySmallCount++] = (uint(i) << 16) | uint(len);
                            }
                            i = end + 2;
                        } else {
                            uint slot = atomicAdd(s_largeCount, 1u);
                            s_largeStarts[slot] = uint(i);
                            i = end + 1;
                        }
                    } else {
                        i++;
                    }
                }
                barrier();

                // Phase 2: sort all small segments (len <= 64) in parallel with zero barriers.
                for (int s = 0; s < mySmallCount; s++) {
                    uint packedSeg = mySmall[s];
                    int segStart = int(packedSeg >> 16);
                    int segLen = int(packedSeg & 0xFFFFu);
                    shellSortShared(segStart, segLen);
                }
                barrier();

                // Phase 3: cooperatively sort each large segment (len > 64) with odd-even mergesort.
                uint largeCount = s_largeCount;
                for (uint s = 0u; s < largeCount; s++) {
                    int segStart = int(s_largeStarts[s]);
                    if (tid == 0) {
                        s_segBound = lineLen;
                    }
                    barrier();
                    for (int pos = segStart + SMALL_LIMIT + tid; pos < lineLen; pos += WG_SIZE) {
                        if (s_data[pos] == 0u) {
                            atomicMin(s_segBound, pos);
                            break;
                        }
                    }
                    barrier();
                    int segLen = s_segBound - segStart;
                    oddEvenMergeSortShared(segStart, segLen);
                }

                // Write resolved source indices to indexImage.
                for (int pos = tid; pos < lineLen; pos += WG_SIZE) {
                    uint v = s_data[pos];
                    uint srcIdx = (v == 0u) ? uint(pos) : (v & 0xFFFFu);
                    ivec2 coord = (sortDir == 0) ? ivec2(pos, lineIdx) : ivec2(lineIdx, pos);
                    imageStore(indexImage, coord, uvec4(srcIdx, 0u, 0u, 0u));
                }
            } else {
                // Fallback for ultra-wide scanlines (> 4032 px, e.g. 4K DCI / 8K / 16K).
                for (int pos = tid; pos < lineLen; pos += WG_SIZE) {
                    ivec2 coord = (sortDir == 0) ? ivec2(pos, lineIdx) : ivec2(lineIdx, pos);
                    imageStore(indexImage, coord, uvec4(packPixel(coord, pos), 0u, 0u, 0u));
                }
                memoryBarrierImage();
                barrier();

                int cursor = 0;
                while (cursor < lineLen) {
                    int segStart = findInImage(cursor, lineLen, lineIdx, true);
                    if (segStart >= lineLen) {
                        break;
                    }

                    int segEnd = findInImage(segStart + 1, lineLen, lineIdx, false);
                    int segLen = segEnd - segStart;

                    if (segLen > 1) {
                        if (segLen <= MAX_SHARED) {
                            for (int k = tid; k < segLen; k += WG_SIZE) {
                                int pos = segStart + k;
                                ivec2 coord = (sortDir == 0) ? ivec2(pos, lineIdx) : ivec2(lineIdx, pos);
                                s_data[k] = imageLoad(indexImage, coord).r;
                            }
                            barrier();
                            oddEvenMergeSortShared(0, segLen);
                            for (int k = tid; k < segLen; k += WG_SIZE) {
                                int pos = segStart + k;
                                ivec2 coord = (sortDir == 0) ? ivec2(pos, lineIdx) : ivec2(lineIdx, pos);
                                imageStore(indexImage, coord, uvec4(s_data[k], 0u, 0u, 0u));
                            }
                            memoryBarrierImage();
                            barrier();
                        } else {
                            oddEvenMergeSortImage(segStart, segLen, lineIdx);
                        }
                    }

                    cursor = segEnd + 1;
                }

                // Unpack final source indices (and map anchors to their own coordinate).
                for (int pos = tid; pos < lineLen; pos += WG_SIZE) {
                    ivec2 coord = (sortDir == 0) ? ivec2(pos, lineIdx) : ivec2(lineIdx, pos);
                    uint v = imageLoad(indexImage, coord).r;
                    uint srcIdx = (v == 0u) ? uint(pos) : (v & 0xFFFFu);
                    imageStore(indexImage, coord, uvec4(srcIdx, 0u, 0u, 0u));
                }
            }
        }
        """;

    private const string GatherRestoreShaderSource = """
        #version 450

        layout(location = 0) in vec2 fragCoord;
        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 0) uniform usampler2D indexTexture;
        layout(set = 0, binding = 1) uniform sampler2D originalTexture;
        layout(constant_id = 0) const int sortDir = 0;

        void main() {
            ivec2 coord = ivec2(gl_FragCoord.xy);
            int srcIdx = int(texelFetch(indexTexture, coord, 0).r);
            ivec2 srcCoord = (sortDir == 0) ? ivec2(srcIdx, coord.y) : ivec2(coord.x, srcIdx);
            vec4 originalAtIdx = texelFetch(originalTexture, coord, 0);
            vec4 srcColor = texelFetch(originalTexture, srcCoord, 0);
            outColor = vec4(srcColor.rgb, originalAtIdx.a);
        }
        """;

    private const string RunsShaderSource = $$"""
        #version 450

        // Each invocation walks one scanline. The indirect arguments count a workgroup per scanline, for the sort, so
        // most of the workgroups here have none left to walk.
        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0) uniform sampler2D srcTexture;
        layout(set = 0, binding = 1, r32ui) uniform uimage2D runImage;
        layout(set = 0, binding = 2, std140) uniform Source { vec4 logical; vec4 raster; vec4 size; } src;

        layout(constant_id = 0) const int sortKeyType = 0;
        layout(constant_id = 1) const int sortDir = 0;

        {{FlowFunctions}}

        {{RunTexels}}

        {{SortKeyFunctions}}

        // Marks a sortable pixel until its run is known.
        const uint SORTABLE = 1u;
        const float OPAQUE = 254.0 / 255.0;
        // Alpha has to rise by more than this to reach another peak, so noise in a soft edge does not end it.
        const float RISE = 2.0 / 255.0;

        int line;
        int lineLen;
        float toEnd;
        float toStart;

        ivec2 texel(int pos) {
            return (sortDir == 0) ? ivec2(pos, line) : ivec2(line, pos);
        }

        // Past the ends of the scanline there is nothing.
        float alphaAt(int pos) {
            return (pos < 0 || pos >= lineLen) ? 0.0 : texelFetch(srcTexture, texel(pos), 0).a;
        }

        uint load(int pos) {
            return imageLoad(runImage, texel(pos)).r;
        }

        void store(int pos, uint value) {
            imageStore(runImage, texel(pos), uvec4(value, 0u, 0u, 0u));
        }

        void storeCarrier(int pos, int carrier) {
            store(pos, (load(pos) & 0x8000FFFFu) | (uint(carrier + 1) << 16));
        }

        // Compares colors without their alpha. By its premultiplied color, an antialiased pixel would sort among darker
        // ones and stand out in the flow, and the transparent parts would count as black.
        bool isSortable(int pos) {
            vec4 color = texelFetch(srcTexture, texel(pos), 0);
            if (color.a <= TRANSPARENT) {
                return false;
            }
            float key = computeKey(vec4(color.rgb / color.a, 1.0));
            return key >= pc.thresholdMin && key <= pc.thresholdMax;
        }

        // Flowing moves what lies past the carrier outward, so this is the alpha that arrives at a pixel.
        float arriving(int pos, int carrier) {
            int source = (pos > carrier)
                ? max(pos - int(ceil(min(toEnd, float(lineLen)))), carrier)
                : min(pos + int(ceil(min(toStart, float(lineLen)))), carrier);
            return alphaAt(source);
        }

        // Where alpha arrives from both sides, the stronger one stays, or else the nearer one.
        void fill(int pos, int carrier) {
            float alpha = arriving(pos, carrier);
            if (alpha <= TRANSPARENT) {
                return;
            }
            int other = carrierOf(load(pos));
            if (other >= 0) {
                float difference = alpha - arriving(pos, other);
                if (difference < -RISE || (difference <= RISE && abs(pos - carrier) >= abs(pos - other))) {
                    return;
                }
            }
            storeCarrier(pos, carrier);
        }

        // Walks a run in the direction it flows and finds what its peaks of alpha carry on over: a gap that it bridges,
        // with the soft edges next to it, anything fainter within reach, and next to something opaque a translucent dip,
        // such as a gap narrower than its antialiasing. Otherwise uneven alpha stays as it is. Returns the last peak.
        int carry(int first, int count, int direction) {
            int peak = first;
            float peakAlpha = 0.0;
            float lowest = 0.0;
            // Whether the run has been transparent since the peak.
            bool carrying = false;
            for (int i = 0; i < count; i++) {
                int pos = first + (i * direction);
                if (kindOf(load(pos)) == INSIDE) {
                    if (!carrying) {
                        for (int soft = peak + direction; soft != pos; soft += direction) {
                            fill(soft, peak);
                        }
                        carrying = true;
                    }
                    fill(pos, peak);
                    continue;
                }

                float alpha = alphaAt(pos);
                bool persists = carrying || peakAlpha >= OPAQUE;
                if (alpha >= min(peakAlpha, OPAQUE) || alpha > (persists ? arriving(pos, peak) : lowest) + RISE) {
                    if (persists && !carrying) {
                        for (int dip = peak + direction; dip != pos; dip += direction) {
                            fill(dip, peak);
                        }
                    }
                    peak = pos;
                    peakAlpha = alpha;
                    lowest = alpha;
                    carrying = false;
                } else if (carrying) {
                    fill(pos, peak);
                } else {
                    lowest = min(lowest, alpha);
                }
            }
            return peak;
        }

        // Whether a run flows past an end: into transparency, or from something opaque into something translucent.
        bool isEdge(int outside, float peak) {
            float alpha = alphaAt(outside);
            return alpha <= TRANSPARENT || (peak >= OPAQUE && alpha < OPAQUE);
        }

        // Claims what a run flows over. It passes behind translucent pixels, up to something opaque or another run.
        void flowOut(int first, int direction, float extent, int start) {
            int count = int(ceil(min(extent, float(lineLen))));
            for (int i = 0; i < count; i++) {
                int pos = first + (i * direction);
                if (pos < 0 || pos >= lineLen || load(pos) != 0u || alphaAt(pos) >= OPAQUE) {
                    return;
                }
                store(pos, OUTSIDE | uint(start + 1));
            }
        }

        // Finds the run that starts at a sortable pixel, and returns where it ends.
        int walkRun(int start) {
            float reach = min(toEnd + toStart, float(lineLen));
            int end = start;
            int count = 0;
            float firstPeak = 0.0;
            float peak;
            for (;;) {
                peak = 0.0;
                bool isFirst = end == start;
                while (end < lineLen && load(end) == SORTABLE) {
                    store(end, uint(start + 1));
                    peak = max(peak, alphaAt(end));
                    count++;
                    end++;
                }
                if (isFirst) {
                    firstPeak = peak;
                }

                // Where the flow bridges the gap to the next run, the two become one.
                if (!isEdge(end, peak)) {
                    break;
                }
                int next = end;
                while (next < lineLen && float(next - end) <= reach && load(next) != SORTABLE && alphaAt(next) < OPAQUE) {
                    next++;
                }
                if (next >= lineLen || float(next - end) > reach || load(next) != SORTABLE || alphaAt(next - 1) > TRANSPARENT) {
                    break;
                }
                for (; end < next; end++) {
                    store(end, INSIDE | uint(start + 1));
                }
            }

            int startCarrier = start;
            if (toEnd > 0.0) {
                storeCarrier(end - 1, carry(start, end - start, 1));
            }
            if (toStart > 0.0) {
                startCarrier = carry(end - 1, end - start, -1);
            }
            store(start, START | uint(end) | (uint(startCarrier + 1) << 16));
            if (end - start > 1) {
                store(start + 1, (load(start + 1) & ~FIELD) | uint(count));
            } else if (toEnd > 0.0 || toStart > 0.0) {
                storeCarrier(start, start);
            }

            if (isEdge(end, peak)) {
                flowOut(end, 1, toEnd, start);
            }
            if (isEdge(start - 1, firstPeak)) {
                flowOut(start - 1, -1, toStart, start);
            }
            return end;
        }

        void main() {
            ivec2 size = textureSize(srcTexture, 0);
            int lineCount = (sortDir == 0) ? size.y : size.x;
            lineLen       = (sortDir == 0) ? size.x : size.y;
            line = int(gl_GlobalInvocationID.x);
            if (line >= lineCount) {
                return;
            }

            int axis = (sortDir == 0) ? 1 : 0;
            float share = flowShare(src.raster[axis] + (float(line) + 0.5) / src.size.z - src.logical[axis]);
            toEnd = pc.lengthToEnd * share * src.size.z;
            toStart = pc.lengthToStart * share * src.size.z;

            for (int pos = 0; pos < lineLen; pos++) {
                store(pos, isSortable(pos) ? SORTABLE : 0u);
            }
            for (int pos = 0; pos < lineLen;) {
                if (load(pos) == SORTABLE) {
                    pos = walkRun(pos);
                } else {
                    pos++;
                }
            }
        }
        """;

    private const string FlowShaderSource = $$"""
        #version 450

        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 0) uniform usampler2D indexTexture;
        layout(set = 0, binding = 1) uniform usampler2D runTexture;
        layout(set = 0, binding = 2) uniform sampler2D originalTexture;
        layout(set = 0, binding = 3, std140) uniform Source { vec4 logical; vec4 raster; vec4 size; } src;
        layout(set = 0, binding = 4, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;

        layout(constant_id = 0) const int sortDir = 0;

        {{FlowFunctions}}

        {{RunTexels}}

        int line;
        int lineLen;

        ivec2 texel(int pos) {
            return (sortDir == 0) ? ivec2(pos, line) : ivec2(line, pos);
        }

        vec4 original(int pos) {
            return texelFetch(originalTexture, texel(pos), 0);
        }

        uint runAt(int pos) {
            return texelFetch(runTexture, texel(pos), 0).r;
        }

        int firstOf(int pos, uint value) {
            uint kind = kindOf(value);
            if (kind == START) {
                return pos;
            }
            return (kind != OUTSIDE && pos > 0 && kindOf(runAt(pos - 1)) == START) ? pos - 1 : int(value & FIELD) - 1;
        }

        // Whether the run flows past its end to a neighbor of that end.
        bool flowsTo(int neighbor, int start) {
            return neighbor < 0 || neighbor >= lineLen || (runAt(neighbor) == (OUTSIDE | uint(start + 1)));
        }

        // The decay is squared because the image is linear, where an even fade looks as if it stopped short.
        float fade(float progress) {
            float level = 1.0 - (pc.decay * clamp(progress, 0.0, 1.0));
            return level * level;
        }

        // What flows out past an end of a run, before it moves. Faint pixels there that the alpha of the carrier has reached
        // count as the carrier does, so that its flow does not end at them.
        float edgeAlpha(int pos, int carrier, int last, int direction) {
            if ((pos - last) * direction > 0) {
                return 0.0;
            }
            bool reached = (pos - carrier) * direction <= 0 || (pos != last && carrierOf(runAt(pos)) >= 0);
            return original(reached ? carrier : pos).a;
        }

        // The alpha that flows out past an end of a run. The edge moves outward by the length, as sharp or soft as it is.
        float flowOut(int pos, int last, int direction, float extent) {
            int carrier = carrierOf(runAt(last));
            if (extent <= 0.0 || (pos - carrier) * direction <= 0) {
                return 0.0;
            }
            float source = float(pos) - (extent * float(direction));
            int below = int(floor(source));
            float alpha = mix(edgeAlpha(below, carrier, last, direction), edgeAlpha(below + 1, carrier, last, direction),
                source - float(below));
            return alpha * fade(float(abs(pos - carrier)) / (float(abs(last - carrier)) + extent));
        }

        void main() {
            vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
            ivec2 coord = ivec2(floor((position - src.raster.xy) * src.size.z));
            ivec2 size = textureSize(originalTexture, 0);
            int pos       = (sortDir == 0) ? coord.x : coord.y;
            line          = (sortDir == 0) ? coord.y : coord.x;
            lineLen       = (sortDir == 0) ? size.x : size.y;
            int lineCount = (sortDir == 0) ? size.y : size.x;
            if (line < 0 || line >= lineCount) {
                outColor = vec4(0.0);
                return;
            }

            int nearest = clamp(pos, 0, lineLen - 1);
            bool inPicture = pos == nearest;
            vec4 own = inPicture ? original(pos) : vec4(0.0);
            uint value = runAt(nearest);
            if (value == 0u) {
                outColor = own;
                return;
            }

            int start = firstOf(nearest, value);
            int end = int(runAt(start) & FIELD);
            int count = (end - start > 1) ? int(runAt(start + 1) & FIELD) : 1;
            int axis = (sortDir == 0) ? 1 : 0;
            float share = flowShare(src.raster[axis] + (float(line) + 0.5) / src.size.z - src.logical[axis]);
            float toEnd = pc.lengthToEnd * share * src.size.z;
            float toStart = pc.lengthToStart * share * src.size.z;
            float pastEnd = flowsTo(end, start) ? toEnd : 0.0;
            float pastStart = flowsTo(start - 1, start) ? toStart : 0.0;

            // The sorted pixels spread evenly from one end of the flow to the other.
            float along = (float(pos - start) + 0.5 + pastStart) / (float(end - start) + pastStart + pastEnd);
            int rank = clamp(int(floor(along * float(count))), 0, count - 1);
            vec4 picked = original(int(texelFetch(indexTexture, texel(start + rank), 0).r));

            bool sorted = inPicture && (kindOf(value) & INSIDE) == 0u;
            float alpha = sorted ? own.a : 0.0;
            int carrier = carrierOf(value);
            if (inPicture && carrier >= 0 && pos != start && pos != end - 1) {
                // By whole pixels, or a gap would show a seam where the flows from both sides meet in the middle of one.
                float extent = min(ceil((pos > carrier) ? toEnd : toStart), float(lineLen));
                int source = (pos > carrier) ? max(pos - int(extent), carrier) : min(pos + int(extent), carrier);
                alpha = max(alpha, original(source).a * fade(float(abs(pos - carrier)) / max(extent, 1.0)));
            }
            alpha = max(alpha, flowOut(pos, end - 1, 1, pastEnd));
            alpha = max(alpha, flowOut(pos, start, -1, pastStart));

            vec4 color = vec4(picked.rgb * (alpha / max(picked.a, TRANSPARENT)), alpha);
            // Pixels that are not sorted stay where they are, in front of the flow.
            outColor = sorted ? color : own + (color * (1.0 - own.a));
        }
        """;

    // Only immutable definitions are retained here. Device pipelines belong to the renderer's cache.
    // Indexed by direction.
    private static readonly ShaderProgram[] s_dispatchPrograms = [.. Enumerable.Range(0, 2).Select(static direction =>
        ShaderProgram.Compute(new ShaderSource(DispatchShaderSource))
            .Specialize([SpecializationConstant.Create(0, direction, ShaderStage.Compute)]))];

    private static readonly ShaderProgram[] s_sortPrograms = CreateSortPrograms(SortShaderSource);

    private static readonly ShaderProgram[] s_flowSortPrograms
        = CreateSortPrograms(SortShaderSource.Replace("#version 450", "#version 450\n#define FLOW"));

    // Indexed by direction.
    private static readonly ShaderProgram[] s_gatherPrograms = [.. Enumerable.Range(0, 2).Select(static direction =>
        ShaderProgram.Fullscreen(new ShaderSource(GatherRestoreShaderSource))
            .Specialize([SpecializationConstant.Create(0, direction, ShaderStage.Fragment)]))];

    // Indexed by (sortKey * 2) + direction.
    private static readonly ShaderProgram[] s_runsPrograms = [.. Enumerable.Range(0, 12).Select(static index =>
        ShaderProgram.Compute(new ShaderSource(RunsShaderSource))
            .Specialize([
                SpecializationConstant.Create(0, index / 2, ShaderStage.Compute),
                SpecializationConstant.Create(1, index % 2, ShaderStage.Compute)
            ]))];

    // Indexed by direction.
    private static readonly ShaderProgram[] s_flowPrograms = [.. Enumerable.Range(0, 2).Select(static direction =>
        ShaderProgram.Fullscreen(new ShaderSource(FlowShaderSource))
            .Specialize([SpecializationConstant.Create(0, direction, ShaderStage.Fragment)]))];

    public PixelSortEffect()
    {
        ScanProperties<PixelSortEffect>();
    }

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_Direction), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PixelSortDirection> Direction { get; } = Property.CreateExpression(PixelSortDirection.Horizontal);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_SortKey), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PixelSortKey> SortKey { get; } = Property.CreateExpression(PixelSortKey.Luminance);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_ThresholdMin), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 100f)]
    public IExpressionProperty<float> ThresholdMin { get; } = Property.CreateAnimatable(25f);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_ThresholdMax), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 100f)]
    public IExpressionProperty<float> ThresholdMax { get; } = Property.CreateAnimatable(80f);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_Ascending), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Ascending { get; } = Property.CreateExpression(true);

    /// <summary>How far the sorted pixels at the edges flow out over transparent parts, in pixels. 0 keeps the picture's alpha.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_FlowLength), Description = nameof(GraphicsStrings.PixelSortEffect_FlowLength_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.PixelSortEffect_Flow))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> FlowLength { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_FlowSide), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PixelSortEffect_Flow))]
    public IExpressionProperty<PixelSortFlowSide> FlowSide { get; } = Property.CreateExpression(PixelSortFlowSide.End);

    /// <summary>How much the length differs from line to line, in percent. At 0 every line flows by the full length.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_FlowVariation), Description = nameof(GraphicsStrings.PixelSortEffect_FlowVariation_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.PixelSortEffect_Flow))]
    [Range(0f, 100f)]
    public IExpressionProperty<float> FlowVariation { get; } = Property.CreateAnimatable(100f);

    /// <summary>About how many lines in a row flow by the same length, in pixels.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_FlowBandThickness), Description = nameof(GraphicsStrings.PixelSortEffect_FlowBandThickness_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.PixelSortEffect_Flow))]
    [Range(1, float.MaxValue)]
    public IExpressionProperty<float> FlowBandThickness { get; } = Property.CreateAnimatable(8f);

    /// <summary>How gradually the length changes from one band to the next, in percent.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_FlowSmoothness), Description = nameof(GraphicsStrings.PixelSortEffect_FlowSmoothness_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.PixelSortEffect_Flow))]
    [Range(0f, 100f)]
    public IExpressionProperty<float> FlowSmoothness { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_FlowSeed), ResourceType = typeof(GraphicsStrings),
        GroupName = nameof(GraphicsStrings.PixelSortEffect_Flow))]
    public IExpressionProperty<int> FlowSeed { get; } = Property.CreateAnimatable(0);

    /// <summary>How far the flow fades out toward its far end, in percent.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_FlowDecay), Description = nameof(GraphicsStrings.PixelSortEffect_FlowDecay_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.PixelSortEffect_Flow))]
    [Range(0f, 100f)]
    public IExpressionProperty<float> FlowDecay { get; } = Property.CreateAnimatable(0f);

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            int sortKey = GetSortKeyIndex(SortKey);
            int direction = GetDirectionIndex(Direction);
            int sortIndex = (sortKey * 4) + (direction * 2) + (Ascending ? 1 : 0);
            if (GetFlow() is { } flow)
            {
                context.ShaderGraph((Dispatch: s_dispatchPrograms[direction], Runs: s_runsPrograms[(sortKey * 2) + direction],
                    Sort: s_flowSortPrograms[sortIndex], Flow: s_flowPrograms[direction], Values: flow, Horizontal: direction == 0),
                    static (graph, state) => BuildFlow(graph, state.Dispatch, state.Runs, state.Sort, state.Flow, state.Values, state.Horizontal));
                return;
            }

            var programs = (
                Dispatch: s_dispatchPrograms[direction],
                Sort: s_sortPrograms[sortIndex],
                Gather: s_gatherPrograms[direction]);
            context.ShaderGraph((Programs: programs,
                Thresholds: new Vector2(ThresholdMin / 100, ThresholdMax / 100)), static (graph, state) =>
            {
                ShaderBuffer dispatchArgs = graph.Buffer<DispatchCommand>("dispatch-args", 1);
                ShaderImage sortedIndices = graph.Image2D("sorted-indices", graph.Source, TextureFormat.R32UInt);
                ShaderImage output = graph.Image2D("sorted", graph.Source);
                sortedIndices.RasterSource = output.RasterSource = graph.Source;
                graph.Compute("dispatch", state.Programs.Dispatch, pass =>
                {
                    pass.SampledImage(0, graph.Source, SamplerState.NearestClamp);
                    pass.StorageBuffer(1, dispatchArgs, ResourceAccess.Write);
                    pass.Dispatch(1);
                });
                graph.Compute("sort", state.Programs.Sort, pass =>
                {
                    pass.SampledImage(0, graph.Source, SamplerState.NearestClamp);
                    pass.StorageImage(1, sortedIndices, ResourceAccess.Write);
                    pass.PushConstants(state.Thresholds);
                    pass.DispatchIndirect(dispatchArgs);
                });
                graph.Fullscreen("gather", state.Programs.Gather, pass =>
                {
                    pass.SampledImage(0, sortedIndices, SamplerState.NearestClamp);
                    pass.SampledImage(1, graph.Source, SamplerState.NearestClamp);
                    pass.ColorAttachment(0, output);
                });
                return graph.Output(output);
            });
        }

        private static ShaderGraphOutput BuildFlow(ShaderGraphBuilder graph, ShaderProgram dispatch, ShaderProgram runsProgram,
            ShaderProgram sort, ShaderProgram flow, FlowValues values, bool horizontal)
        {
            ShaderBuffer dispatchArgs = graph.Buffer<DispatchCommand>("dispatch-args", 1);
            ShaderImage runs = graph.Image2D("runs", graph.Source, TextureFormat.R32UInt);
            ShaderImage sortedIndices = graph.Image2D("sorted-indices", graph.Source, TextureFormat.R32UInt);
            runs.RasterSource = sortedIndices.RasterSource = graph.Source;
            ShaderImage output = graph.Image2D("flowed", graph.Source);
            output.BoundsTransforms = horizontal
                ? [Matrix.CreateTranslation(-values.LengthToStart, 0), Matrix.CreateTranslation(values.LengthToEnd, 0)]
                : [Matrix.CreateTranslation(0, -values.LengthToStart), Matrix.CreateTranslation(0, values.LengthToEnd)];
            graph.Compute("dispatch", dispatch, pass =>
            {
                pass.SampledImage(0, graph.Source, SamplerState.NearestClamp);
                pass.StorageBuffer(1, dispatchArgs, ResourceAccess.Write);
                pass.Dispatch(1);
            });
            graph.Compute("runs", runsProgram, pass =>
            {
                pass.SampledImage(0, graph.Source, SamplerState.NearestClamp);
                pass.StorageImage(1, runs, ResourceAccess.Write);
                pass.ImageParameters(2, graph.Source);
                pass.PushConstants(values);
                pass.DispatchIndirect(dispatchArgs);
            });
            graph.Compute("sort", sort, pass =>
            {
                pass.SampledImage(0, graph.Source, SamplerState.NearestClamp);
                pass.StorageImage(1, sortedIndices, ResourceAccess.Write);
                pass.SampledImage(2, runs, SamplerState.NearestClamp);
                pass.PushConstants(new Vector2(values.ThresholdMin, values.ThresholdMax));
                pass.DispatchIndirect(dispatchArgs);
            });
            graph.Fullscreen("flow", flow, pass =>
            {
                pass.SampledImage(0, sortedIndices, SamplerState.NearestClamp);
                pass.SampledImage(1, runs, SamplerState.NearestClamp);
                pass.SampledImage(2, graph.Source, SamplerState.NearestClamp);
                pass.ImageParameters(3, graph.Source);
                pass.ImageParameters(4, output);
                pass.PushConstants(values);
                pass.PartialImages();
                pass.ColorAttachment(0, output);
            });
            return graph.Output(output);
        }

        private FlowValues? GetFlow()
        {
            (bool toEnd, bool toStart) = FlowSide switch
            {
                PixelSortFlowSide.End => (true, false),
                PixelSortFlowSide.Start => (false, true),
                PixelSortFlowSide.Both => (true, true),
                _ => throw new ArgumentOutOfRangeException(nameof(FlowSide), FlowSide, null),
            };
            if (!float.IsFinite(FlowLength) || FlowLength <= 0 || !float.IsFinite(FlowVariation)
                || !float.IsFinite(FlowBandThickness) || !float.IsFinite(FlowSmoothness) || !float.IsFinite(FlowDecay))
                return null;

            return new(ThresholdMin / 100, ThresholdMax / 100, toEnd ? FlowLength : 0, toStart ? FlowLength : 0,
                Math.Clamp(FlowVariation, 0, 100) / 100, Math.Max(FlowBandThickness, 1), Math.Clamp(FlowSmoothness, 0, 100) / 100,
                Math.Clamp(FlowDecay, 0, 100) / 100, FlowSeed);
        }

        private static int GetSortKeyIndex(PixelSortKey sortKey)
            => Enum.IsDefined(sortKey)
                ? (int)sortKey
                : throw new ArgumentOutOfRangeException(nameof(sortKey), sortKey, null);

        private static int GetDirectionIndex(PixelSortDirection direction)
            => Enum.IsDefined(direction)
                ? (int)direction
                : throw new ArgumentOutOfRangeException(nameof(direction), direction, null);
    }

    // Indexed by (sortKey * 4) + (direction * 2) + (ascending ? 1 : 0).
    private static ShaderProgram[] CreateSortPrograms(string source) => [.. Enumerable.Range(0, 24).Select(index =>
        ShaderProgram.Compute(new ShaderSource(source))
            .Specialize([
                SpecializationConstant.Create(0, index / 4, ShaderStage.Compute),
                SpecializationConstant.Create(1, (index / 2) % 2, ShaderStage.Compute),
                SpecializationConstant.Create(2, index % 2, ShaderStage.Compute)
            ]))];

    // The push constants of FlowFunctions.
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FlowValues(float ThresholdMin, float ThresholdMax, float LengthToEnd, float LengthToStart,
        float Variation, float BandThickness, float Smoothness, float Decay, int Seed);
}
