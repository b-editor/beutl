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
/// With an extension, Edges (compute, finds where each scanline turns transparent) and Extend (fullscreen gather that
/// also draws the colors at those edges out over the transparent parts) take the place of Gather.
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

    private const string SortShaderSource = """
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
            int straightColor;
        } pc;

        const int WG_SIZE = 128;
        const int MAX_SHARED = 4032;
        const int SMALL_LIMIT = 64;
        const int MAX_LARGE_SEGMENTS = 62;

        // 4032*4 + 62*4 + 4 + 4 = 16,384 bytes (fits within Vulkan 1.0 guaranteed minimum maxComputeSharedMemorySize).
        shared uint s_data[MAX_SHARED];
        shared uint s_largeStarts[MAX_LARGE_SEGMENTS];
        shared uint s_largeCount;
        shared int s_segBound;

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

        bool comesAfter(uint a, uint b) {
            return (ascending == 1) ? (a > b) : (a < b);
        }

        // Packs (half-float encoded key << 16) | originalIndex into a single non-zero uint for sortable pixels,
        // or 0u for anchor pixels. Positive IEEE 754 binary16 bit patterns preserve numeric order, and placing
        // originalIndex in the low 16 bits preserves stable tie-breaking (and exact reversal when descending).
        uint packPixel(ivec2 coord, int idx) {
            vec4 color = texelFetch(srcTexture, coord, 0);
            if (pc.straightColor != 0) {
                // An extension draws the pixel at an edge out into a streak. By its premultiplied color, an antialiased
                // pixel would sort among darker ones and stand out there, and the transparent parts would count as black.
                if (color.a <= 1.0 / 255.0) {
                    return 0u;
                }
                color.rgb /= color.a;
            }
            float key = computeKey(color);
            if (!(key >= pc.thresholdMin && key <= pc.thresholdMax)) {
                return 0u;
            }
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

    // The streaks lie behind the picture, and each starts at an edge pixel: where alpha peaks before it falls. Every texel
    // names the edge pixel before it on the scanline in the low 16 bits and the one after it in the high 16 bits, each as
    // a position plus one, or 0 where there is none or something opaque hides its streak. As an edge pixel names the next
    // one whose streak shows through it, the names form a chain.
    private const string EdgeNames = """
        const float TRANSPARENT = 1.0 / 255.0;
        const uint POSITION = 0x7FFFu;
        // Marks an edge that no transparent pixel separates from the texel that names it.
        const uint CONNECTED = 0x8000u;
        """;

    private const string EdgesShaderSource = $$"""
        #version 450

        // Each invocation walks one scanline. The indirect arguments count a workgroup per scanline, for the sort, so
        // most of the workgroups here have none left to walk.
        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0) uniform sampler2D srcTexture;
        layout(set = 0, binding = 1, r32ui) uniform uimage2D edgeImage;

        layout(constant_id = 0) const int sortDir = 0;

        {{EdgeNames}}
        const float OPAQUE = 254.0 / 255.0;
        // Alpha has to rise by more than this to reach another peak, so noise in a soft edge does not end it.
        const float RISE = 2.0 / 255.0;

        int line;

        ivec2 texel(int pos) {
            return (sortDir == 0) ? ivec2(pos, line) : ivec2(line, pos);
        }

        void name(int pos, uint edge, bool before) {
            uint other = before ? (imageLoad(edgeImage, texel(pos)).r & 0xFFFF0000u) : 0u;
            imageStore(edgeImage, texel(pos), uvec4(other | (before ? edge : (edge << 16)), 0u, 0u, 0u));
        }

        void walk(int first, int direction, int lineLen, bool before) {
            uint edge = 0u;
            int peak = -1;
            float peakAlpha = 0.0;
            float lowest = 0.0;
            bool falling = false;
            for (int i = 0; i < lineLen; i++) {
                int pos = first + (i * direction);
                float alpha = texelFetch(srcTexture, texel(pos), 0).a;
                if (alpha <= TRANSPARENT) {
                    if (peak >= 0) {
                        edge = uint(peak + 1);
                        peak = -1;
                    }
                    name(pos, edge, before);
                } else if (peak < 0 || alpha >= min(peakAlpha, OPAQUE) || alpha > lowest + RISE) {
                    if (peak >= 0 && falling) {
                        edge = uint(peak + 1) | CONNECTED;
                    }
                    if (alpha >= OPAQUE) {
                        edge = 0u;
                    }
                    peak = pos;
                    peakAlpha = alpha;
                    lowest = alpha;
                    falling = false;
                    name(pos, edge, before);
                } else {
                    lowest = min(lowest, alpha);
                    falling = true;
                    name(pos, uint(peak + 1) | CONNECTED, before);
                }
            }
        }

        void main() {
            ivec2 size = textureSize(srcTexture, 0);
            int lineCount = (sortDir == 0) ? size.y : size.x;
            int lineLen   = (sortDir == 0) ? size.x : size.y;
            line = int(gl_GlobalInvocationID.x);
            if (line >= lineCount) {
                return;
            }

            // The first walk also clears the half that the second one fills in.
            walk(lineLen - 1, -1, lineLen, false);
            walk(0, 1, lineLen, true);
        }
        """;

    private const string ExtendShaderSource = $$"""
        #version 450

        layout(location = 0) out vec4 outColor;

        layout(set = 0, binding = 0) uniform usampler2D indexTexture;
        layout(set = 0, binding = 1) uniform usampler2D edgeTexture;
        layout(set = 0, binding = 2) uniform sampler2D originalTexture;
        layout(set = 0, binding = 3, std140) uniform Source { vec4 logical; vec4 raster; vec4 size; } src;
        layout(set = 0, binding = 4, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;

        layout(constant_id = 0) const int sortDir = 0;

        layout(push_constant) uniform PushConstants {
            float lengthToEnd;
            float lengthToStart;
            float decay;
        } pc;

        {{EdgeNames}}
        // How many streaks are drawn behind each other. Only translucent pixels let one show through.
        const int MAX_STREAKS = 4;

        int line;

        ivec2 texel(int pos) {
            return (sortDir == 0) ? ivec2(pos, line) : ivec2(line, pos);
        }

        float alphaAt(int pos) {
            return texelFetch(originalTexture, texel(pos), 0).a;
        }

        uint edgeName(int pos, bool before) {
            uint names = texelFetch(edgeTexture, texel(pos), 0).r;
            return before ? (names & 0xFFFFu) : (names >> 16);
        }

        // The color the sort picked, with the alpha of where it lands.
        vec4 sortedColor(int pos) {
            int srcIdx = int(texelFetch(indexTexture, texel(pos), 0).r);
            vec4 picked = texelFetch(originalTexture, texel(srcIdx), 0);
            float alpha = alphaAt(pos);
            return vec4((picked.a > TRANSPARENT) ? picked.rgb * (alpha / picked.a) : picked.rgb, alpha);
        }

        // Puts a streak behind a color. One that starts at an edge connected to it makes up only for the alpha lost since
        // that edge, so where a translucent part fades into its own streak, no denser band shows.
        vec4 putBehind(vec4 color, vec4 streak, bool connected) {
            float share = connected
                ? max(streak.a - color.a, 0.0) / max(streak.a, TRANSPARENT)
                : 1.0 - color.a;
            return color + (streak * share);
        }

        // How strongly an edge shows this many texels past it. The last texel fades with how much of it is covered. The
        // decay is squared because the image is linear, where an even fade looks as if it stopped short.
        float reach(int texels, float extent) {
            if (texels <= 0 || extent <= 0.0) {
                return 0.0;
            }
            float covered = clamp(extent - float(texels - 1), 0.0, 1.0);
            float level = 1.0 - pc.decay * min((float(texels) - 0.5) / extent, 1.0);
            return covered * level * level;
        }

        // What the edges on one side of a pixel show there. Returns the distance to the nearest of them in texels, and
        // the alpha they would have without the decay.
        vec4 streaks(int pos, uint edge, bool before, float extent, out int away, out float solid) {
            vec4 color = vec4(0.0);
            away = 0;
            solid = 0.0;
            for (int i = 0; i < MAX_STREAKS && edge != 0u; i++) {
                int from = int(edge & POSITION) - 1;
                int texels = before ? (pos - from) : (from - pos);
                float strength = reach(texels, extent);
                if (strength <= 0.0) {
                    break;
                }
                vec4 streak = sortedColor(from);
                bool connected = i > 0 && (edge & CONNECTED) != 0u;
                color = putBehind(color, streak * strength, connected);
                solid = connected ? max(solid, streak.a) : solid + (streak.a * (1.0 - solid));
                if (i == 0) {
                    away = texels;
                }
                edge = edgeName(from, before);
            }
            return color;
        }

        void main() {
            vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
            ivec2 coord = ivec2(floor((position - src.raster.xy) * src.size.z));
            ivec2 size = textureSize(originalTexture, 0);
            int pos       = (sortDir == 0) ? coord.x : coord.y;
            line          = (sortDir == 0) ? coord.y : coord.x;
            int lineLen   = (sortDir == 0) ? size.x : size.y;
            int lineCount = (sortDir == 0) ? size.y : size.x;
            if (line < 0 || line >= lineCount) {
                outColor = vec4(0.0);
                return;
            }

            // Past the picture, its outermost pixel is the edge, and it names the ones behind it.
            int nearest = clamp(pos, 0, lineLen - 1);
            bool inside = pos == nearest;
            bool cut = !inside && alphaAt(nearest) > TRANSPARENT;
            uint edgeBefore = cut ? uint(nearest + 1) : edgeName(nearest, true);
            uint edgeAfter = cut ? uint(nearest + 1) : edgeName(nearest, false);

            int awayBefore, awayAfter;
            float solidBefore, solidAfter;
            vec4 streak = streaks(pos, edgeBefore, true, pc.lengthToEnd * src.size.z, awayBefore, solidBefore);
            vec4 after = streaks(pos, edgeAfter, false, pc.lengthToStart * src.size.z, awayAfter, solidAfter);
            bool connected = (streak.a > 0.0 && (edgeBefore & CONNECTED) != 0u) || (after.a > 0.0 && (edgeAfter & CONNECTED) != 0u);
            if (streak.a <= 0.0) {
                streak = after;
            } else if (after.a > 0.0) {
                // Where two streaks meet, each blends into the other on the way to the other's edge.
                float weightBefore = streak.a * float(awayAfter);
                float weightAfter = after.a * float(awayBefore);
                float alpha = streak.a + after.a - (streak.a * after.a / max(solidBefore, solidAfter));
                streak = mix(streak / streak.a, after / after.a, weightAfter / (weightBefore + weightAfter)) * alpha;
            }

            outColor = putBehind(inside ? sortedColor(pos) : vec4(0.0), streak, connected);
        }
        """;

    // Only immutable definitions are retained here. Device pipelines belong to the renderer's cache.
    // Indexed by direction.
    private static readonly ShaderProgram[] s_dispatchPrograms = [.. Enumerable.Range(0, 2).Select(static direction =>
        ShaderProgram.Compute(new ShaderSource(DispatchShaderSource))
            .Specialize([SpecializationConstant.Create(0, direction, ShaderStage.Compute)]))];

    // Indexed by (sortKey * 4) + (direction * 2) + (ascending ? 1 : 0).
    private static readonly ShaderProgram[] s_sortPrograms = [.. Enumerable.Range(0, 24).Select(static index =>
        ShaderProgram.Compute(new ShaderSource(SortShaderSource))
            .Specialize([
                SpecializationConstant.Create(0, index / 4, ShaderStage.Compute),
                SpecializationConstant.Create(1, (index / 2) % 2, ShaderStage.Compute),
                SpecializationConstant.Create(2, index % 2, ShaderStage.Compute)
            ]))];

    // Indexed by direction.
    private static readonly ShaderProgram[] s_gatherPrograms = [.. Enumerable.Range(0, 2).Select(static direction =>
        ShaderProgram.Fullscreen(new ShaderSource(GatherRestoreShaderSource))
            .Specialize([SpecializationConstant.Create(0, direction, ShaderStage.Fragment)]))];

    // Indexed by direction.
    private static readonly ShaderProgram[] s_edgesPrograms = [.. Enumerable.Range(0, 2).Select(static direction =>
        ShaderProgram.Compute(new ShaderSource(EdgesShaderSource))
            .Specialize([SpecializationConstant.Create(0, direction, ShaderStage.Compute)]))];

    // Indexed by direction.
    private static readonly ShaderProgram[] s_extendPrograms = [.. Enumerable.Range(0, 2).Select(static direction =>
        ShaderProgram.Fullscreen(new ShaderSource(ExtendShaderSource))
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

    /// <summary>How far the colors at the edges are drawn out over transparent parts, in pixels. 0 leaves the picture's alpha as it is.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_ExtensionLength),
        Description = nameof(GraphicsStrings.PixelSortEffect_ExtensionLength_Description), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> ExtensionLength { get; } = Property.CreateAnimatable(0f);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_ExtensionSide), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<PixelSortExtensionSide> ExtensionSide { get; } = Property.CreateExpression(PixelSortExtensionSide.End);

    /// <summary>How far the extension fades out toward its far end, in percent. 0 keeps an even strength.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_ExtensionDecay),
        Description = nameof(GraphicsStrings.PixelSortEffect_ExtensionDecay_Description), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 100f)]
    public IExpressionProperty<float> ExtensionDecay { get; } = Property.CreateAnimatable(100f);

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
            int sortKey = GetSortKeyIndex(SortKey);
            int direction = GetDirectionIndex(Direction);
            int sortIndex = (sortKey * 4) + (direction * 2) + (Ascending ? 1 : 0);
            var programs = (
                Dispatch: s_dispatchPrograms[direction],
                Sort: s_sortPrograms[sortIndex],
                Gather: s_gatherPrograms[direction],
                Edges: s_edgesPrograms[direction],
                Extend: s_extendPrograms[direction]);
            context.ShaderGraph((Programs: programs,
                Thresholds: new Vector2(ThresholdMin / 100, ThresholdMax / 100), Extension: GetExtension(),
                Horizontal: direction == 0), static (graph, state) =>
            {
                ShaderBuffer dispatchArgs = graph.Buffer<DispatchCommand>("dispatch-args", 1);
                ShaderImage sortedIndices = graph.Image2D("sorted-indices", graph.Source, TextureFormat.R32UInt);
                sortedIndices.RasterSource = graph.Source;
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
                    pass.PushConstants(new SortValues(state.Thresholds.X, state.Thresholds.Y, state.Extension.HasValue ? 1 : 0));
                    pass.DispatchIndirect(dispatchArgs);
                });
                if (state.Extension is { } extension)
                    return Extend(graph, state.Programs.Edges, state.Programs.Extend, dispatchArgs, sortedIndices, extension, state.Horizontal);

                ShaderImage output = graph.Image2D("sorted", graph.Source);
                output.RasterSource = graph.Source;
                graph.Fullscreen("gather", state.Programs.Gather, pass =>
                {
                    pass.SampledImage(0, sortedIndices, SamplerState.NearestClamp);
                    pass.SampledImage(1, graph.Source, SamplerState.NearestClamp);
                    pass.ColorAttachment(0, output);
                });
                return graph.Output(output);
            });
        }

        private static ShaderGraphOutput Extend(ShaderGraphBuilder graph, ShaderProgram edgesProgram, ShaderProgram extendProgram,
            ShaderBuffer dispatchArgs, ShaderImage sortedIndices, ExtensionValues extension, bool horizontal)
        {
            ShaderImage edges = graph.Image2D("edges", graph.Source, TextureFormat.R32UInt);
            edges.RasterSource = graph.Source;
            ShaderImage output = graph.Image2D("extended", graph.Source);
            output.BoundsTransforms = horizontal
                ? [Matrix.CreateTranslation(-extension.LengthToStart, 0), Matrix.CreateTranslation(extension.LengthToEnd, 0)]
                : [Matrix.CreateTranslation(0, -extension.LengthToStart), Matrix.CreateTranslation(0, extension.LengthToEnd)];
            graph.Compute("edges", edgesProgram, pass =>
            {
                pass.SampledImage(0, graph.Source, SamplerState.NearestClamp);
                pass.StorageImage(1, edges, ResourceAccess.Write);
                pass.DispatchIndirect(dispatchArgs);
            });
            graph.Fullscreen("extend", extendProgram, pass =>
            {
                pass.SampledImage(0, sortedIndices, SamplerState.NearestClamp);
                pass.SampledImage(1, edges, SamplerState.NearestClamp);
                pass.SampledImage(2, graph.Source, SamplerState.NearestClamp);
                pass.ImageParameters(3, graph.Source);
                pass.ImageParameters(4, output);
                pass.PushConstants(extension);
                pass.PartialImages();
                pass.ColorAttachment(0, output);
            });
            return graph.Output(output);
        }

        private ExtensionValues? GetExtension()
        {
            (bool toEnd, bool toStart) = ExtensionSide switch
            {
                PixelSortExtensionSide.End => (true, false),
                PixelSortExtensionSide.Start => (false, true),
                PixelSortExtensionSide.Both => (true, true),
                _ => throw new ArgumentOutOfRangeException(nameof(ExtensionSide), ExtensionSide, null),
            };
            if (!float.IsFinite(ExtensionLength) || ExtensionLength <= 0 || !float.IsFinite(ExtensionDecay))
                return null;

            return new(toEnd ? ExtensionLength : 0, toStart ? ExtensionLength : 0, Math.Clamp(ExtensionDecay, 0, 100) / 100);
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

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SortValues(float ThresholdMin, float ThresholdMax, int StraightColor);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ExtensionValues(float LengthToEnd, float LengthToStart, float Decay);
}
