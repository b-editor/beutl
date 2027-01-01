using System.ComponentModel.DataAnnotations;
using System.Numerics;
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
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> ThresholdMin { get; } = Property.CreateAnimatable(25f);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_ThresholdMax), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 100f)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> ThresholdMax { get; } = Property.CreateAnimatable(80f);

    [Display(Name = nameof(GraphicsStrings.PixelSortEffect_Ascending), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Ascending { get; } = Property.CreateExpression(true);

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

        private static int GetSortKeyIndex(PixelSortKey sortKey)
            => Enum.IsDefined(sortKey)
                ? (int)sortKey
                : throw new ArgumentOutOfRangeException(nameof(sortKey), sortKey, null);

        private static int GetDirectionIndex(PixelSortDirection direction)
            => Enum.IsDefined(direction)
                ? (int)direction
                : throw new ArgumentOutOfRangeException(nameof(direction), direction, null);
    }
}
