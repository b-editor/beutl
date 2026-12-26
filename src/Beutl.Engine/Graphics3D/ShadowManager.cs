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
    private PointShadowPass[] _pointShadowPasses = [];

    private ITextureArray? _shadowMapArray;
    private ITextureCubeArray? _shadowMapCubeArray;

    // The resolution whose maps could not be made, so that it is not tried again on every frame.
    private ShadowResolution? _failedResolution2D;
    private ShadowResolution? _failedResolutionCube;

    private readonly ShadowInfo[] _shadowInfos;
    private int _activeShadowCount2D;
    private int _activeShadowCountCube;

    private bool _disposed;

    public ShadowManager(IGraphicsContext context, IShaderCompiler shaderCompiler)
    {
        _context = context;
        _shaderCompiler = shaderCompiler;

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

    internal int ShadowMapSize2D { get; private set; }

    internal int CubeFaceSize { get; private set; }

    internal static int GetShadowMapSize(ShadowResolution resolution) =>
        resolution switch
        {
            ShadowResolution.Low => ShadowPass.DefaultShadowMapSize / 2,
            ShadowResolution.High => ShadowPass.DefaultShadowMapSize * 2,
            _ => ShadowPass.DefaultShadowMapSize,
        };

    internal static int GetCubeFaceSize(ShadowResolution resolution) =>
        resolution switch
        {
            ShadowResolution.Low => PointShadowPass.DefaultCubeFaceSize / 2,
            ShadowResolution.High => PointShadowPass.DefaultCubeFaceSize * 2,
            _ => PointShadowPass.DefaultCubeFaceSize,
        };

    internal static float SanitizeSoftness(float softness) =>
        float.IsFinite(softness) ? Math.Clamp(softness, 0f, 20f) : 1f;

    // A device that cannot attach the standard size is refused before it gets here. A limit of zero or less means
    // that the device reported none.
    internal static int ClampToDeviceLimit(int size, int reportedLimit, int standardSize) =>
        reportedLimit <= 0 ? size : Math.Min(size, Math.Max(reportedLimit, standardSize));

    /// <summary>
    /// Initializes the shadow manager.
    /// </summary>
    public void Initialize()
    {
        Replace2D(ShadowPass.DefaultShadowMapSize);
        ReplaceCube(PointShadowPass.DefaultCubeFaceSize);
    }

    /// <summary>
    /// Brings the 2D shadow maps to <paramref name="resolution"/>, or keeps the current ones if that fails.
    /// </summary>
    internal void EnsureShadowMap2DResolution(ShadowResolution resolution)
    {
        int limit = Device3DExtentBudget.FromContext(_context).MaxAttachmentDimension;
        int size = ClampToDeviceLimit(GetShadowMapSize(resolution), limit, ShadowPass.DefaultShadowMapSize);
        EnsureSize(resolution, size, ShadowMapSize2D, ref _failedResolution2D, Replace2D);
    }

    /// <summary>
    /// Brings the cube shadow maps to <paramref name="resolution"/>, or keeps the current ones if that fails.
    /// </summary>
    internal void EnsureCubeResolution(ShadowResolution resolution)
    {
        int limit = Device3DExtentBudget.FromContext(_context).ResolveCubeFaceAttachmentBudget();
        int size = ClampToDeviceLimit(GetCubeFaceSize(resolution), limit, PointShadowPass.DefaultCubeFaceSize);
        EnsureSize(resolution, size, CubeFaceSize, ref _failedResolutionCube, ReplaceCube);
    }

    private static void EnsureSize(
        ShadowResolution resolution,
        int size,
        int currentSize,
        ref ShadowResolution? failed,
        Action<int> replace
    )
    {
        if (failed != resolution)
            failed = null;
        if (size == currentSize || failed != null)
            return;

        try
        {
            replace(size);
        }
        catch (Exception ex)
        {
            failed = resolution;
            s_logger.LogWarning(
                ex,
                "Failed to make {Size} px shadow maps. Keeping the {CurrentSize} px ones.",
                size,
                currentSize
            );
        }
    }

    private void Replace2D(int size)
    {
        ITextureArray? maps = null;
        ShadowPass? pass = null;
        try
        {
            maps = _context.CreateTextureArray(size, size, MaxShadowMaps2D, TextureFormat.Depth32Float);
            pass = new ShadowPass(_context, _shaderCompiler) { MapSize = size };
            pass.Initialize(size, size);
        }
        catch
        {
            RenderNode3D.DisposeResources([pass, maps]);
            throw;
        }

        IDisposable?[] previous = [_shadowPass2D, _shadowMapArray];
        (_shadowPass2D, _shadowMapArray, ShadowMapSize2D) = (pass, maps, size);
        RenderNode3D.DisposeResources(previous);
    }

    private void ReplaceCube(int faceSize)
    {
        ITextureCubeArray? maps = null;
        var passes = new PointShadowPass[MaxShadowMapsCube];
        try
        {
            maps = _context.CreateTextureCubeArray(faceSize, MaxShadowMapsCube, TextureFormat.Depth32Float);
            for (int i = 0; i < passes.Length; i++)
            {
                passes[i] = new PointShadowPass(_context, _shaderCompiler) { FaceSize = faceSize };
                passes[i].Initialize(faceSize, faceSize);
            }
        }
        catch
        {
            RenderNode3D.DisposeResources([.. passes, maps]);
            throw;
        }

        IDisposable?[] previous = [.. _pointShadowPasses, _shadowMapCubeArray];
        (_pointShadowPasses, _shadowMapCubeArray, CubeFaceSize) = (passes, maps, faceSize);
        RenderNode3D.DisposeResources(previous);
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
        float sceneRadius
    )
    {
        var lightToShadowIndex = new Dictionary<int, int>();
        _activeShadowCount2D = 0;
        _activeShadowCountCube = 0;

        Array.Clear(_shadowInfos);

        int shadowInfoIndex = 0;

        for (
            int lightIndex = 0;
            lightIndex < lights.Count && shadowInfoIndex < ShadowInfoArray.MaxShadows;
            lightIndex++
        )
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
        float sceneRadius
    )
    {
        var shadowPass = _shadowPass2D!;
        shadowPass.SetupForDirectionalLight(light, sceneCenter, sceneRadius);
        ExecuteAndCopyToArray(shadowPass, objects);

        return new ShadowInfo
        {
            LightViewProjection = shadowPass.LightViewProjection,
            LightPosition = Vector3.Zero, // Not used for directional
            FarPlane = light.ShadowDistance,
        };
    }

    private ShadowInfo RenderSpotLightShadow(SpotLight3D.Resource light, IReadOnlyList<Object3D.Resource> objects)
    {
        var shadowPass = _shadowPass2D!;
        shadowPass.SetupForSpotLight(light);
        ExecuteAndCopyToArray(shadowPass, objects);

        return new ShadowInfo
        {
            LightViewProjection = shadowPass.LightViewProjection,
            LightPosition = light.Position,
            FarPlane = light.Range,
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

    private ShadowInfo RenderPointLightShadow(PointLight3D.Resource light, IReadOnlyList<Object3D.Resource> objects)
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
                    _context.CopyTextureToCubeArrayFace(
                        faceTexture,
                        _shadowMapCubeArray,
                        _activeShadowCountCube,
                        faceIndex
                    );
                }
            }
        }

        return new ShadowInfo
        {
            LightViewProjection = Matrix4x4.Identity, // Not used for point lights
            LightPosition = light.Position,
            FarPlane = light.Range,
        };
    }

    /// <summary>
    /// Gets the shadow data for uploading to GPU.
    /// </summary>
    public ShadowUBO GetShadowUBO()
    {
        var ubo = new ShadowUBO { ShadowCount2D = _activeShadowCount2D, ShadowCountCube = _activeShadowCountCube };

        for (int i = 0; i < ShadowInfoArray.MaxShadows; i++)
        {
            ubo.Shadows[i] = _shadowInfos[i];
        }

        return ubo;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        RenderNode3D.DisposeResources([_shadowPass2D, .. _pointShadowPasses, _shadowMapArray, _shadowMapCubeArray]);
    }
}
