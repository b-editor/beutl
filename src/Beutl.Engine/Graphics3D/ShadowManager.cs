using System.Numerics;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Nodes;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Graphics3D;

/// <summary>
/// Manages shadow rendering for all shadow-casting lights.
/// </summary>
internal sealed class ShadowManager : IDisposable
{
    public const int MaxShadowMaps2D = 4;
    public const int MaxShadowMapsCube = 4;

    private static readonly ILogger s_logger = Log.CreateLogger<ShadowManager>();

    private readonly IGraphicsContext _context;
    private readonly IShaderCompiler _shaderCompiler;

    internal float SurfaceDensity { get; set; } = 1f;

    // Shared by every 2D light: its matrix rides in push constants, and its map is copied out before the next clear.
    private ShadowPass? _shadowPass2D;
    private readonly PointShadowPass[] _pointShadowPasses;

    private ITextureArray? _shadowMapArray;
    private ITextureCubeArray? _shadowMapCubeArray;

    private int _shadowMapSize2D = ShadowPass.DefaultShadowMapSize;
    private int _cubeFaceSize = PointShadowPass.DefaultCubeFaceSize;
    private ShadowResolution? _failedShadowMapResolution2D;
    private ShadowResolution? _failedCubeResolution;

    private readonly ShadowInfo[] _shadowInfos;
    private int _activeShadowCount2D;
    private int _activeShadowCountCube;

    private bool _disposed;

    public ShadowManager(IGraphicsContext context, IShaderCompiler shaderCompiler)
    {
        _context = context;
        _shaderCompiler = shaderCompiler;

        _pointShadowPasses = new PointShadowPass[MaxShadowMapsCube];
        _shadowInfos = new ShadowInfo[ShadowInfoArray.MaxShadows];
    }

    /// <summary>
    /// Gets the number of active 2D shadow maps.
    /// </summary>
    public int ActiveShadowCount2D => _activeShadowCount2D;

    /// <summary>
    /// Gets the number of active cube shadow maps.
    /// </summary>
    public int ActiveShadowCountCube => _activeShadowCountCube;

    /// <summary>
    /// Gets the 2D shadow map array texture.
    /// </summary>
    public ITextureArray? ShadowMapArray => _shadowMapArray;

    /// <summary>
    /// Gets the cube shadow map array texture.
    /// </summary>
    public ITextureCubeArray? ShadowMapCubeArray => _shadowMapCubeArray;

    internal int ShadowMapSize2D => _shadowMapSize2D;

    internal int CubeFaceSize => _cubeFaceSize;

    internal static int GetShadowMapSize(ShadowResolution resolution) => resolution switch
    {
        ShadowResolution.Low => 1024,
        ShadowResolution.Standard => ShadowPass.DefaultShadowMapSize,
        ShadowResolution.High => 4096,
        _ => throw new ArgumentOutOfRangeException(nameof(resolution)),
    };

    internal static int GetCubeFaceSize(ShadowResolution resolution) => resolution switch
    {
        ShadowResolution.Low => 512,
        ShadowResolution.Standard => PointShadowPass.DefaultCubeFaceSize,
        ShadowResolution.High => 2048,
        _ => throw new ArgumentOutOfRangeException(nameof(resolution)),
    };

    internal static float SanitizeSoftness(float softness)
        => float.IsFinite(softness) ? Math.Clamp(softness, 0f, 20f) : 1f;

    internal static int ClampToDeviceLimit(int size, int reportedLimit, int standardSize)
    {
        if (reportedLimit <= 0)
            return size;

        int limit = Math.Max(reportedLimit, standardSize);
        return Math.Min(size, limit);
    }

    internal bool RequiresSoftShadowKernel()
    {
        if (_activeShadowCount2D > 0 && _shadowMapSize2D != ShadowPass.DefaultShadowMapSize)
            return true;
        if (_activeShadowCountCube > 0 && _cubeFaceSize != PointShadowPass.DefaultCubeFaceSize)
            return true;

        int shadowCount = _activeShadowCount2D + _activeShadowCountCube;
        for (int i = 0; i < shadowCount; i++)
        {
            if (_shadowInfos[i].Softness != 1f)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Initializes the shadow manager.
    /// </summary>
    public void Initialize()
    {
        ShadowPass? shadowPass2D = null;
        var pointShadowPasses = new PointShadowPass?[MaxShadowMapsCube];
        ITextureArray? shadowMapArray = null;
        ITextureCubeArray? shadowMapCubeArray = null;
        try
        {
            shadowPass2D = new ShadowPass(_context, _shaderCompiler);
            shadowPass2D.Initialize(ShadowPass.DefaultShadowMapSize, ShadowPass.DefaultShadowMapSize);

            for (int i = 0; i < MaxShadowMapsCube; i++)
            {
                pointShadowPasses[i] = new PointShadowPass(_context, _shaderCompiler);
                pointShadowPasses[i]!.Initialize(PointShadowPass.DefaultCubeFaceSize, PointShadowPass.DefaultCubeFaceSize);
            }

            shadowMapArray = _context.CreateTextureArray(
                ShadowPass.DefaultShadowMapSize,
                ShadowPass.DefaultShadowMapSize,
                MaxShadowMaps2D,
                TextureFormat.Depth32Float);

            shadowMapCubeArray = _context.CreateTextureCubeArray(
                PointShadowPass.DefaultCubeFaceSize,
                MaxShadowMapsCube,
                TextureFormat.Depth32Float);
        }
        catch (Exception failure)
        {
            IDisposable?[] created =
            [
                shadowPass2D, .. pointShadowPasses,
                shadowMapArray, shadowMapCubeArray,
            ];
            try
            {
                RenderNode3D.DisposeResources(created);
            }
            catch (Exception disposal)
            {
                throw new AggregateException(failure, disposal);
            }

            throw;
        }

        _shadowPass2D = shadowPass2D;
        for (int i = 0; i < MaxShadowMapsCube; i++)
            _pointShadowPasses[i] = pointShadowPasses[i]!;
        _shadowMapArray = shadowMapArray;
        _shadowMapCubeArray = shadowMapCubeArray;
        _shadowMapSize2D = ShadowPass.DefaultShadowMapSize;
        _cubeFaceSize = PointShadowPass.DefaultCubeFaceSize;
        _failedShadowMapResolution2D = null;
        _failedCubeResolution = null;
    }

    /// <summary>
    /// Resizes the 2D shadow maps for <paramref name="resolution"/> when the device allows it.
    /// </summary>
    internal void EnsureShadowMap2DResolution(ShadowResolution resolution)
    {
        if (_failedShadowMapResolution2D is { } failed && failed != resolution)
            _failedShadowMapResolution2D = null;

        int requested = GetShadowMapSize(resolution);
        int limit = Device3DExtentBudget.FromContext(_context).MaxAttachmentDimension;
        int size = ClampToDeviceLimit(requested, limit, ShadowPass.DefaultShadowMapSize);
        if (size == _shadowMapSize2D)
            return;
        if (_failedShadowMapResolution2D == resolution)
            return;

        try
        {
            ReplaceShadowMap2D(size);
            _shadowMapSize2D = size;
        }
        catch (Exception failure)
        {
            _failedShadowMapResolution2D = resolution;
            s_logger.LogWarning(
                failure,
                "Failed to allocate the 2D shadow maps at {Size} px; keeping the {Current} px maps.",
                size,
                _shadowMapSize2D);
        }
    }

    /// <summary>
    /// Resizes the cube shadow maps for <paramref name="resolution"/> when the device allows it.
    /// </summary>
    internal void EnsureCubeResolution(ShadowResolution resolution)
    {
        if (_failedCubeResolution is { } failed && failed != resolution)
            _failedCubeResolution = null;

        int requested = GetCubeFaceSize(resolution);
        int limit = Device3DExtentBudget.FromContext(_context).ResolveCubeFaceAttachmentBudget();
        int size = ClampToDeviceLimit(requested, limit, PointShadowPass.DefaultCubeFaceSize);
        if (size == _cubeFaceSize)
            return;
        if (_failedCubeResolution == resolution)
            return;

        try
        {
            ReplaceShadowMapsCube(size);
            _cubeFaceSize = size;
        }
        catch (Exception failure)
        {
            _failedCubeResolution = resolution;
            s_logger.LogWarning(
                failure,
                "Failed to allocate the cube shadow maps at {Size} px; keeping the {Current} px maps.",
                size,
                _cubeFaceSize);
        }
    }

    private void ReplaceShadowMap2D(int size)
    {
        ITextureArray newArray = _context.CreateTextureArray(
            size,
            size,
            MaxShadowMaps2D,
            TextureFormat.Depth32Float);

        try
        {
            ShadowPass.ShadowMapAllocation allocation = _shadowPass2D!.PrepareShadowMap(size, size);
            try
            {
                _shadowPass2D.CommitShadowMap(allocation);
            }
            finally
            {
                allocation.Dispose();
            }
        }
        catch
        {
            newArray.Dispose();
            throw;
        }

        ITextureArray? oldArray = _shadowMapArray;
        _shadowMapArray = newArray;
        RenderNode3D.DisposeResources([oldArray]);
    }

    private void ReplaceShadowMapsCube(int size)
    {
        ITextureCubeArray newArray = _context.CreateTextureCubeArray(
            size,
            MaxShadowMapsCube,
            TextureFormat.Depth32Float);

        var allocations = new PointShadowPass.ShadowMapAllocation?[MaxShadowMapsCube];
        try
        {
            for (int i = 0; i < MaxShadowMapsCube; i++)
                allocations[i] = _pointShadowPasses[i].PrepareShadowMap(size);

            for (int i = 0; i < MaxShadowMapsCube; i++)
                _pointShadowPasses[i].CommitShadowMap(allocations[i]!);
        }
        catch (Exception failure)
        {
            Exception? disposalFailure = null;
            foreach (PointShadowPass.ShadowMapAllocation? allocation in allocations)
            {
                try
                {
                    allocation?.Dispose();
                }
                catch (Exception disposal)
                {
                    disposalFailure ??= disposal;
                }
            }

            try
            {
                newArray.Dispose();
            }
            catch (Exception disposal)
            {
                disposalFailure ??= disposal;
            }

            if (disposalFailure is not null)
                throw new AggregateException(failure, disposalFailure);

            throw;
        }

        ITextureCubeArray? oldArray = _shadowMapCubeArray;
        _shadowMapCubeArray = newArray;
        RenderNode3D.DisposeResources([oldArray]);
    }

    /// <summary>
    /// Renders shadow maps for all shadow-casting lights.
    /// </summary>
    /// <param name="lights">The light resources.</param>
    /// <param name="objects">The objects to render shadows for.</param>
    /// <param name="sceneCenter">Center of the scene for directional light shadows.</param>
    /// <param name="sceneRadius">Radius of the scene for directional light shadows.</param>
    /// <returns>A mapping of light index to shadow info index.</returns>
    public Dictionary<int, int> RenderShadows(
        IReadOnlyList<Light3D.Resource> lights,
        IReadOnlyList<Object3D.Resource> objects,
        Vector3 sceneCenter,
        float sceneRadius)
    {
        var lightToShadowIndex = new Dictionary<int, int>();
        _activeShadowCount2D = 0;
        _activeShadowCountCube = 0;

        Array.Clear(_shadowInfos);

        int shadowInfoIndex = 0;

        for (int lightIndex = 0; lightIndex < lights.Count && shadowInfoIndex < ShadowInfoArray.MaxShadows; lightIndex++)
        {
            var light = lights[lightIndex];

            if (!light.CastsShadow || !light.IsEnabled)
                continue;

            ShadowInfo shadowInfo;

            switch (light)
            {
                case DirectionalLight3D.Resource directionalLight:
                    if (_activeShadowCount2D >= MaxShadowMaps2D)
                        continue;

                    shadowInfo = RenderDirectionalLightShadow(directionalLight, objects, sceneCenter, sceneRadius);
                    shadowInfo.ShadowMapIndex = _activeShadowCount2D;
                    shadowInfo.ShadowType = (int)ShadowType.Map2D;
                    _activeShadowCount2D++;
                    break;

                case SpotLight3D.Resource spotLight:
                    if (_activeShadowCount2D >= MaxShadowMaps2D)
                        continue;

                    shadowInfo = RenderSpotLightShadow(spotLight, objects);
                    shadowInfo.ShadowMapIndex = _activeShadowCount2D;
                    shadowInfo.ShadowType = (int)ShadowType.Map2D;
                    _activeShadowCount2D++;
                    break;

                case PointLight3D.Resource pointLight:
                    if (_activeShadowCountCube >= MaxShadowMapsCube)
                        continue;

                    shadowInfo = RenderPointLightShadow(pointLight, objects);
                    shadowInfo.ShadowMapIndex = _activeShadowCountCube;
                    shadowInfo.ShadowType = (int)ShadowType.Cube;
                    _activeShadowCountCube++;
                    break;

                default:
                    continue;
            }

            shadowInfo.Bias = light.ShadowBias;
            shadowInfo.NormalBias = light.ShadowNormalBias;
            shadowInfo.ShadowStrength = light.ShadowStrength;
            shadowInfo.Softness = SanitizeSoftness(light.ShadowSoftness);

            _shadowInfos[shadowInfoIndex] = shadowInfo;
            lightToShadowIndex[lightIndex] = shadowInfoIndex;
            shadowInfoIndex++;
        }

        return lightToShadowIndex;
    }

    private ShadowInfo RenderDirectionalLightShadow(
        DirectionalLight3D.Resource light,
        IReadOnlyList<Object3D.Resource> objects,
        Vector3 sceneCenter,
        float sceneRadius)
    {
        var shadowPass = _shadowPass2D!;
        shadowPass.SetupForDirectionalLight(light, sceneCenter, sceneRadius);
        ExecuteAndCopyToArray(shadowPass, objects);

        return new ShadowInfo
        {
            LightViewProjection = shadowPass.LightViewProjection,
            LightPosition = Vector3.Zero, // Not used for directional
            FarPlane = light.ShadowDistance
        };
    }

    private ShadowInfo RenderSpotLightShadow(
        SpotLight3D.Resource light,
        IReadOnlyList<Object3D.Resource> objects)
    {
        var shadowPass = _shadowPass2D!;
        shadowPass.SetupForSpotLight(light);
        ExecuteAndCopyToArray(shadowPass, objects);

        return new ShadowInfo
        {
            LightViewProjection = shadowPass.LightViewProjection,
            LightPosition = light.Position,
            FarPlane = light.Range
        };
    }

    /// <summary>Renders <paramref name="shadowPass"/> and copies its depth into the current 2D shadow map layer.</summary>
    private void ExecuteAndCopyToArray(ShadowPass shadowPass, IReadOnlyList<Object3D.Resource> objects)
    {
        shadowPass.SurfaceDensity = SurfaceDensity;
        shadowPass.Execute(objects);

        if (shadowPass.ShadowDepthTexture != null && _shadowMapArray != null)
        {
            _context.CopyTextureToArrayLayer(shadowPass.ShadowDepthTexture, _shadowMapArray, _activeShadowCount2D);
        }
    }

    private ShadowInfo RenderPointLightShadow(
        PointLight3D.Resource light,
        IReadOnlyList<Object3D.Resource> objects)
    {
        var shadowPass = _pointShadowPasses[_activeShadowCountCube];
        shadowPass.SetupForPointLight(light);
        shadowPass.SurfaceDensity = SurfaceDensity;
        shadowPass.Execute(objects);

        if (_shadowMapCubeArray != null)
        {
            var faceTextures = shadowPass.FaceDepthTextures;
            for (int faceIndex = 0; faceIndex < 6; faceIndex++)
            {
                var faceTexture = faceTextures[faceIndex];
                if (faceTexture != null)
                {
                    _context.CopyTextureToCubeArrayFace(faceTexture, _shadowMapCubeArray, _activeShadowCountCube, faceIndex);
                }
            }
        }

        return new ShadowInfo
        {
            LightViewProjection = Matrix4x4.Identity, // Not used for point lights
            LightPosition = light.Position,
            FarPlane = light.Range
        };
    }

    /// <summary>
    /// Gets the shadow data for uploading to GPU.
    /// </summary>
    public ShadowUBO GetShadowUBO()
    {
        var ubo = new ShadowUBO
        {
            ShadowCount2D = _activeShadowCount2D,
            ShadowCountCube = _activeShadowCountCube
        };

        for (int i = 0; i < ShadowInfoArray.MaxShadows; i++)
        {
            ubo.Shadows[i] = _shadowInfos[i];
        }

        return ubo;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        RenderNode3D.DisposeResources([_shadowPass2D, .. _pointShadowPasses,
            _shadowMapArray, _shadowMapCubeArray]);
    }
}
