using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Serialization;
using Beutl.Engine;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Meshes;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;
using Silk.NET.Assimp;

namespace Beutl.Graphics3D.Models;

/// <summary>
/// Represents mesh data loaded from a 3D model file.
/// </summary>
internal readonly record struct MeshData(
    ImmutableArray<Vertex3D> Vertices,
    ImmutableArray<uint> Indices,
    int MaterialIndex,
    string? Name
);

/// <summary>
/// Represents material data loaded from a 3D model file.
/// </summary>
/// <param name="BlendOpacity">The opacity of a see-through material, or null for one that is not blended.</param>
internal readonly record struct MaterialData(
    Color Albedo,
    Color Emissive,
    float Metallic,
    float Roughness,
    string? AlbedoMapPath,
    string? NormalMapPath,
    string? MetallicRoughnessMapPath,
    string? EmissiveMapPath,
    string? AOMapPath,
    float AlphaCutoff,
    bool DoubleSided,
    float? BlendOpacity
);

/// <summary>
/// A node of an imported model hierarchy, in Beutl's space.
/// </summary>
internal sealed class ModelNode
{
    public required string? Name { get; init; }
    public required Vector3 Position { get; init; }
    public required Vector3 Rotation { get; init; }
    public required Vector3 Scale { get; init; }
    public required ImmutableArray<int> MeshIndices { get; init; }
    public required ImmutableArray<ModelNode> Children { get; init; }
}

/// <summary>
/// A source that loads 3D model files using Assimp.
/// </summary>
[JsonConverter(typeof(ModelSourceJsonConverter))]
[SuppressResourceClassGeneration]
public class ModelSource : EngineObject, IFileSource
{
    private static readonly ILogger s_logger = Log.CreateLogger<ModelSource>();
    private Uri? _uri;
    private string? _basePath;
    private readonly List<MeshData> _meshDataList = [];
    private readonly List<LocalMeshEntry> _localMeshes = [];
    private readonly List<MaterialData> _materialDataList = [];
    private ModelNode? _rootNode;
    private Matrix4x4 _toYUp = Matrix4x4.Identity;
    private readonly HashSet<string> _dependencies = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, string> _embeddedTextures = [];
    // Several maps and materials can name one file, so a load logs each missing file once.
    private readonly HashSet<string> _missingTextures = new(StringComparer.Ordinal);

    private readonly record struct LocalMeshEntry(MeshData Data, Matrix4x4 Matrix);

    internal IReadOnlyCollection<string> Dependencies => _dependencies;
    internal IReadOnlyCollection<string> MissingTextures => _missingTextures;
    internal bool HasNodeTree => _rootNode != null;
    internal ModelNode? RootNode => _rootNode;

    public new Uri Uri
    {
        get => _uri ?? throw new InvalidOperationException("URI is not set.");
        protected set
        {
            if (_uri == value) return;
            _uri = value;
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Uri)));
        }
    }

    public bool HasUri => _uri != null;

    /// <summary>
    /// Gets the number of meshes loaded from the model file.
    /// </summary>
    public int MeshCount => _rootNode != null ? _localMeshes.Count : _meshDataList.Count;

    /// <summary>
    /// Gets the number of materials loaded from the model file.
    /// </summary>
    public int MaterialCount => _materialDataList.Count;

    /// <summary>
    /// Gets the mesh data at the specified index.
    /// </summary>
    internal MeshData GetMeshData(int index)
        => _rootNode != null ? BakeMesh(_localMeshes[index]) : _meshDataList[index];

    internal MeshData GetLocalMeshData(int index)
        => _rootNode != null ? _localMeshes[index].Data : _meshDataList[index];

    internal static string? CleanMeshName(string? name, string? path)
        => IsGeneratedName(name, path, isRoot: false) ? null : name;

    /// <summary>
    /// Gets the material data at the specified index.
    /// </summary>
    internal MaterialData GetMaterialData(int index) => _materialDataList[index];

    /// <summary>
    /// Reads a 3D model from the specified URI using Assimp.
    /// </summary>
    public void ReadFrom(Uri uri)
    {
        Uri = uri;
        _meshDataList.Clear();
        _localMeshes.Clear();
        _rootNode = null;
        _materialDataList.Clear();
        _dependencies.Clear();
        _embeddedTextures.Clear();
        _missingTextures.Clear();

        string path = uri.LocalPath;
        if (!System.IO.File.Exists(path))
            throw new FileNotFoundException($"Model file not found: {path}");

        _basePath = System.IO.Path.GetDirectoryName(path);
        LoadWithAssimp(path);
        RaiseEdited();
    }

    internal void RelinkFrom(ModelSource loaded)
    {
        Uri = loaded.Uri;
        _basePath = loaded._basePath;
        _toYUp = loaded._toYUp;
        _meshDataList.Clear();
        _meshDataList.AddRange(loaded._meshDataList);
        _localMeshes.Clear();
        _localMeshes.AddRange(loaded._localMeshes);
        _rootNode = loaded._rootNode;
        _materialDataList.Clear();
        _materialDataList.AddRange(loaded._materialDataList);
        _dependencies.Clear();
        _dependencies.UnionWith(loaded._dependencies);
        _missingTextures.Clear();
        _missingTextures.UnionWith(loaded._missingTextures);
        _embeddedTextures.Clear();
        foreach (var pair in loaded._embeddedTextures) _embeddedTextures.Add(pair.Key, pair.Value);
        RaiseEdited();
    }

    internal ModelSource CaptureState()
    {
        var snapshot = new ModelSource();
        snapshot.RelinkFrom(this);
        return snapshot;
    }

    private unsafe void LoadWithAssimp(string path)
    {
        using var assimp = Assimp.GetApi();
        using var fileSystem = new ModelImportFileIO(_basePath!);
        FileIO fileIO = fileSystem.FileIO;
        var properties = assimp.CreatePropertyStore();
        if (properties == null)
            throw new OutOfMemoryException("Could not allocate Assimp import properties.");

        Scene* scene = null;
        Scene* flatScene = null;
        PropertyStore* flatProperties = null;
        try
        {
            assimp.SetImportPropertyInteger(properties, "IMPORT_FBX_PRESERVE_PIVOTS", 0);
            scene = assimp.ImportFileExWithProperties(
                path,
                (uint)(PostProcessSteps.Triangulate |
                       PostProcessSteps.GenerateNormals |
                       PostProcessSteps.CalculateTangentSpace |
                       PostProcessSteps.JoinIdenticalVertices |
                       PostProcessSteps.FlipWindingOrder |
                       PostProcessSteps.FlipUVs),
                &fileIO,
                properties);

            if (scene == null ||
                (scene->MFlags & (uint)SceneFlags.Incomplete) != 0 ||
                scene->MRootNode == null)
            {
                var error = assimp.GetErrorStringS();
                if (fileSystem.MissingPaths.Count > 0)
                    throw new InvalidOperationException($"Failed to load model: {error}",
                        new FileNotFoundException("A required model file is missing.", fileSystem.MissingPaths.First()));
                throw new InvalidOperationException($"Failed to load model: {error}");
            }

            // Process materials first
            _toYUp = GetRotationToYUp(scene, path);
            string extension = System.IO.Path.GetExtension(path);
            bool isGltf = extension.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".glb", StringComparison.OrdinalIgnoreCase);
            ProcessMaterials(assimp, scene, isGltf);

            if (!TryBuildNodeTree(scene, path))
            {
                _localMeshes.Clear();
                _rootNode = null;
                assimp.ReleaseImport(scene);
                scene = null;
                flatProperties = assimp.CreatePropertyStore();
                if (flatProperties == null)
                    throw new OutOfMemoryException("Could not allocate Assimp import properties.");
                assimp.SetImportPropertyInteger(flatProperties, "PP_PTV_KEEP_HIERARCHY", 1);
                flatScene = assimp.ImportFileExWithProperties(
                    path,
                    (uint)(PostProcessSteps.Triangulate |
                           PostProcessSteps.GenerateNormals |
                           PostProcessSteps.CalculateTangentSpace |
                           PostProcessSteps.JoinIdenticalVertices |
                           PostProcessSteps.PreTransformVertices |
                           PostProcessSteps.FlipWindingOrder |
                           PostProcessSteps.FlipUVs),
                    &fileIO,
                    flatProperties);
                if (flatScene == null ||
                    (flatScene->MFlags & (uint)SceneFlags.Incomplete) != 0 ||
                    flatScene->MRootNode == null)
                {
                    var error = assimp.GetErrorStringS();
                    if (fileSystem.MissingPaths.Count > 0)
                        throw new InvalidOperationException($"Failed to load model: {error}",
                            new FileNotFoundException("A required model file is missing.", fileSystem.MissingPaths.First()));
                    throw new InvalidOperationException($"Failed to load model: {error}");
                }
                _meshDataList.Clear();
                ProcessNode(flatScene->MRootNode, flatScene);
            }
            _dependencies.UnionWith(fileSystem.Paths);
        }
        finally
        {
            if (scene != null)
                assimp.ReleaseImport(scene);
            if (flatScene != null)
                assimp.ReleaseImport(flatScene);
            if (flatProperties != null)
                assimp.ReleasePropertyStore(flatProperties);
            assimp.ReleasePropertyStore(properties);
        }
    }

    // The rotation that turns the file's up axis into +Y. Formats that record it (FBX among them) say so in
    // the scene metadata; 3DS and Blender files are Z-up by convention; anything else is taken as Y-up.
    private static unsafe Matrix4x4 GetRotationToYUp(Scene* scene, string path)
    {
        int? upAxis = null;
        int upSign = 1;
        Metadata* metadata = scene->MMetaData;
        if (metadata != null)
        {
            for (uint i = 0; i < metadata->MNumProperties; i++)
            {
                MetadataEntry entry = metadata->MValues[i];
                if (entry.MType != MetadataType.Int32 || entry.MData == null)
                    continue;

                string key = metadata->MKeys[i].AsString;
                if (key == "UpAxis")
                    upAxis = *(int*)entry.MData;
                else if (key == "UpAxisSign")
                    upSign = *(int*)entry.MData < 0 ? -1 : 1;
            }
        }

        upAxis ??= System.IO.Path.GetExtension(path).ToLowerInvariant() is ".3ds" or ".blend" ? 2 : 1;
        float half = MathF.PI / 2;
        return (upAxis, upSign) switch
        {
            (0, 1) => Matrix4x4.CreateRotationZ(half),
            (0, _) => Matrix4x4.CreateRotationZ(-half),
            (2, 1) => Matrix4x4.CreateRotationX(-half),
            (2, _) => Matrix4x4.CreateRotationX(half),
            (_, -1) => Matrix4x4.CreateRotationX(MathF.PI),
            _ => Matrix4x4.Identity,
        };
    }

    private unsafe void ProcessMaterials(Assimp assimp, Scene* scene, bool isGltf)
    {
        for (uint i = 0; i < scene->MNumMaterials; i++)
        {
            var material = scene->MMaterials[i];
            ProcessMaterial(assimp, scene, material, isGltf);
        }
    }

    private unsafe void ProcessMaterial(Assimp assimp, Scene* scene, Material* material, bool isGltf)
    {
        Vector4 diffuseColor = new(1, 1, 1, 1);
        assimp.GetMaterialColor(material, Assimp.MatkeyColorDiffuse, 0, 0, ref diffuseColor);

        Vector4 emissiveColor = new(0, 0, 0, 1);
        assimp.GetMaterialColor(material, Assimp.MatkeyColorEmissive, 0, 0, ref emissiveColor);

        float shininess = 0f;
        uint max = 1;
        assimp.GetMaterialFloatArray(material, Assimp.MatkeyShininess, 0, 0, ref shininess, ref max);
        // Convert shininess to roughness: roughness = 1 - sqrt(shininess / 256)
        float roughness = shininess > 0 ? 1f - MathF.Sqrt(MathF.Min(shininess, 256f) / 256f) : 0.5f;

        float opacity = 1f;
        max = 1;
        assimp.GetMaterialFloatArray(material, Assimp.MatkeyOpacity, 0, 0, ref opacity, ref max);

        float metallic = 0f;
        max = 1;
        if (assimp.GetMaterialFloatArray(material, Assimp.MatkeyMetallicFactor, 0, 0, ref metallic, ref max) != Return.Success)
        {
            // Fall back to reflectivity as a proxy for metallic
            assimp.GetMaterialFloatArray(material, Assimp.MatkeyReflectivity, 0, 0, ref metallic, ref max);
        }

        float pbrRoughness = roughness;
        max = 1;
        if (assimp.GetMaterialFloatArray(material, Assimp.MatkeyRoughnessFactor, 0, 0, ref pbrRoughness, ref max) == Return.Success)
        {
            roughness = pbrRoughness;
        }

        string? albedoMapPath = GetTexturePath(assimp, scene, material, TextureType.Diffuse, TextureType.BaseColor);
        string? normalMapPath = GetTexturePath(assimp, scene, material, TextureType.Normals, TextureType.Height);
        string? metallicRoughnessMapPath = GetTexturePath(assimp, scene, material, TextureType.Unknown, TextureType.Metalness);
        string? emissiveMapPath = GetTexturePath(assimp, scene, material, TextureType.Emissive, TextureType.EmissionColor);
        string? aoMapPath = GetTexturePath(assimp, scene, material, TextureType.AmbientOcclusion, TextureType.Lightmap);

        int twoSided = 0;
        max = 1;
        assimp.GetMaterialIntegerArray(material, Assimp.MatkeyTwosided, 0, 0, ref twoSided, ref max);

        // Other formats have no mode, and some exporters write opacity 0 for opaque materials.
        float alpha = isGltf ? diffuseColor.W : opacity;
        string alphaMode = isGltf ? GetGltfAlphaMode(assimp, material) : opacity is > 0f and < 1f ? "BLEND" : "OPAQUE";
        bool isTransparent = alphaMode == "BLEND" && alpha < 1f;
        float alphaCutoff = 0f;
        if (alphaMode == "MASK")
        {
            alphaCutoff = 0.5f;
            max = 1;
            assimp.GetMaterialFloatArray(material, "$mat.gltf.alphaCutoff", 0, 0, ref alphaCutoff, ref max);
        }
        else if (alphaMode == "BLEND" && !isTransparent)
        {
            // The alpha is in the map, if there is any: exporters write BLEND for opaque parts too. A cut-out keeps
            // the lighting and the depth that blending would lose.
            alphaCutoff = 0.5f;
        }

        _materialDataList.Add(new MaterialData(
            Color.FromArgb(
                // Rounded up, so that an alpha that just reaches the cutoff still does in 8 bits.
                alphaMode == "MASK" ? (byte)MathF.Ceiling(Math.Clamp(alpha, 0f, 1f) * 255) : (byte)255,
                (byte)(diffuseColor.X * 255),
                (byte)(diffuseColor.Y * 255),
                (byte)(diffuseColor.Z * 255)),
            Color.FromArgb(
                255,
                (byte)(emissiveColor.X * 255),
                (byte)(emissiveColor.Y * 255),
                (byte)(emissiveColor.Z * 255)),
            metallic,
            roughness,
            albedoMapPath,
            normalMapPath,
            metallicRoughnessMapPath,
            emissiveMapPath,
            aoMapPath,
            alphaCutoff,
            twoSided != 0,
            isTransparent ? alpha : null));
    }

    private static unsafe string GetGltfAlphaMode(Assimp assimp, Material* material)
    {
        AssimpString mode = default;
        return assimp.GetMaterialString(material, "$mat.gltf.alphaMode", 0, 0, ref mode) == Return.Success
            ? mode.AsString
            : "OPAQUE";
    }

    /// <summary>
    /// Gets the texture path for <paramref name="type"/>, or for <paramref name="fallback"/> when the material has
    /// none of the first type.
    /// </summary>
    private unsafe string? GetTexturePath(
        Assimp assimp, Scene* scene, Material* material, TextureType type, TextureType fallback)
    {
        return GetTexturePath(assimp, scene, material, type) ?? GetTexturePath(assimp, scene, material, fallback);
    }

    private unsafe string? GetTexturePath(Assimp assimp, Scene* scene, Material* material, TextureType type)
    {
        uint textureCount = assimp.GetMaterialTextureCount(material, type);
        if (textureCount == 0)
            return null;

        AssimpString pathStr = default;
        var result = assimp.GetMaterialTexture(
            material, type, 0, ref pathStr,
            null, null, null, null, null, null);

        if (result != Return.Success || pathStr.Length == 0)
            return null;

        // Embedded textures use keys such as "*0", not filesystem paths. Keep the
        // encoded image in a data URI so it survives scene release, save and export.
        Texture* embedded = FindEmbeddedTexture(scene, pathStr.AsString);
        if (embedded != null)
        {
            if (!_embeddedTextures.TryGetValue((nint)embedded, out string? dataUri))
            {
                dataUri = EncodeEmbeddedTexture(embedded);
                _embeddedTextures.Add((nint)embedded, dataUri);
            }
            return dataUri;
        }

        string texturePath = pathStr.AsString.Replace('\\', Path.DirectorySeparatorChar);

        if (!Path.IsPathRooted(texturePath) && _basePath != null)
        {
            texturePath = Path.Combine(_basePath, texturePath);
        }

        if (!System.IO.File.Exists(texturePath))
        {
            if (_missingTextures.Add(texturePath))
                s_logger.LogWarning("Texture {Texture} of model {Model} was not found.", texturePath, Uri.LocalPath);
            return null;
        }

        texturePath = Path.GetFullPath(texturePath);
        _dependencies.Add(texturePath);
        return texturePath;
    }

    internal static unsafe string EncodeEmbeddedTexture(Texture* texture)
    {
        if (texture->MHeight == 0)
        {
            byte[] encoded = new ReadOnlySpan<byte>(texture->PcData, checked((int)texture->MWidth)).ToArray();
            return UriHelper.CreateBase64DataUri("application/octet-stream", encoded).AbsoluteUri;
        }

        // aiTexel stores BGRA bytes; encode raw embedded images once for persistence.
        int width = checked((int)texture->MWidth);
        int height = checked((int)texture->MHeight);
        using var bitmap = new Bitmap(width, height);
        for (int y = 0; y < height; y++)
            new ReadOnlySpan<byte>(texture->PcData + checked(y * width), checked(width * 4)).CopyTo(bitmap.GetRow(y));
        using var stream = new MemoryStream();
        if (!bitmap.Save(stream, Graphics.EncodedImageFormat.Png))
            throw new InvalidOperationException("Failed to encode an embedded model texture.");
        return UriHelper.CreateBase64DataUri("image/png", stream.ToArray()).AbsoluteUri;
    }

    private static unsafe Texture* FindEmbeddedTexture(Scene* scene, string key)
    {
        // Mirror Assimp's scene lookup. Some bundled builds do not export its C helper.
        if (key.StartsWith('*') && uint.TryParse(key.AsSpan(1), out uint index))
            return index < scene->MNumTextures ? scene->MTextures[index] : null;

        string name = Path.GetFileName(key.Replace('\\', '/'));
        for (uint i = 0; i < scene->MNumTextures; i++)
        {
            Texture* texture = scene->MTextures[i];
            if (Path.GetFileName(texture->MFilename.AsString.Replace('\\', '/')) == name)
                return texture;
        }
        return null;
    }

    private unsafe bool TryBuildNodeTree(Scene* scene, string path)
    {
        _localMeshes.Clear();
        _rootNode = null;
        bool success = true;
        ModelNode? root = BuildNode(
            scene->MRootNode, scene, path, isRoot: true, mirrorIn: 0,
            Matrix4x4.Identity, Matrix4x4.Identity, ref success);
        if (!success || root == null)
        {
            _localMeshes.Clear();
            return false;
        }
        _rootNode = root;
        return true;
    }

    private unsafe ModelNode? BuildNode(
        Node* node, Scene* scene, string path, bool isRoot, int mirrorIn,
        Matrix4x4 parentExact, Matrix4x4 parentComposed, ref bool success)
    {
        Matrix4x4 c = Matrix4x4.CreateScale(1, -1, -1);
        Matrix4x4 localFile = Matrix4x4.Transpose(node->MTransformation);
        Matrix4x4 local = isRoot ? c * localFile * _toYUp * c : c * localFile * c;
        float determinant = local.GetDeterminant();
        if (!float.IsFinite(determinant) || determinant == 0f)
        {
            success = false;
            return null;
        }

        int mirrorOut = mirrorIn ^ (determinant < 0 ? 1 : 0);
        Matrix4x4 f = Matrix4x4.CreateScale(-1, 1, 1);
        Matrix4x4 exactLocal = (mirrorOut != 0 ? f : Matrix4x4.Identity)
            * local
            * (mirrorIn != 0 ? f : Matrix4x4.Identity);
        if (!Matrix4x4.Decompose(exactLocal, out Vector3 scale, out Quaternion rotation, out Vector3 translation))
        {
            success = false;
            return null;
        }

        Vector3 rotationDegrees = RoundNearInteger(
            Viewport3DTransformMath.QuaternionToEulerDegrees(rotation, Vector3.Zero));
        scale = RoundNearInteger(scale);
        translation = RoundNearInteger(translation);

        Matrix4x4 composedLocal = ComposeLocal(translation, rotationDegrees, scale);
        Matrix4x4 exactWorld = exactLocal * parentExact;
        Matrix4x4 composedWorld = composedLocal * parentComposed;
        if (node->MNumMeshes > 0 && !MatricesClose(exactWorld, composedWorld))
        {
            success = false;
            return null;
        }

        var meshIndices = ImmutableArray.CreateBuilder<int>((int)node->MNumMeshes);
        for (uint i = 0; i < node->MNumMeshes; i++)
        {
            var mesh = scene->MMeshes[node->MMeshes[i]];
            int index = _localMeshes.Count;
            _localMeshes.Add(new LocalMeshEntry(ReadLocalMesh(mesh, mirrorOut != 0), exactWorld));
            meshIndices.Add(index);
        }

        var children = ImmutableArray.CreateBuilder<ModelNode>((int)node->MNumChildren);
        for (uint i = 0; i < node->MNumChildren; i++)
        {
            ModelNode? child = BuildNode(
                node->MChildren[i], scene, path, isRoot: false, mirrorOut,
                exactWorld, composedWorld, ref success);
            if (!success || child == null)
                return null;
            children.Add(child);
        }

        string rawName = node->MName.AsString;
        string? name = IsGeneratedName(rawName, path, isRoot) ? null : rawName;
        return new ModelNode
        {
            Name = name,
            Position = translation,
            Rotation = rotationDegrees,
            Scale = scale,
            MeshIndices = meshIndices.ToImmutable(),
            Children = children.ToImmutable(),
        };
    }

    private static Matrix4x4 ComposeLocal(Vector3 position, Vector3 rotationDegrees, Vector3 scale)
    {
        Matrix4x4 scaleMatrix = Matrix4x4.CreateScale(scale);
        Matrix4x4 rotationMatrix = Matrix4x4.CreateFromYawPitchRoll(
            MathUtilities.Deg2Rad(rotationDegrees.Y),
            MathUtilities.Deg2Rad(rotationDegrees.X),
            MathUtilities.Deg2Rad(rotationDegrees.Z));
        Matrix4x4 translationMatrix = Matrix4x4.CreateTranslation(position);
        return scaleMatrix * rotationMatrix * translationMatrix;
    }

    private static Vector3 RoundNearInteger(Vector3 value)
        => new(RoundNearInteger(value.X), RoundNearInteger(value.Y), RoundNearInteger(value.Z));

    private static float RoundNearInteger(float value)
    {
        float rounded = MathF.Round(value);
        if (MathF.Abs(value - rounded) < 1e-5f)
            return rounded == 0f ? 0f : rounded;
        return value;
    }

    private static bool MatricesClose(in Matrix4x4 first, in Matrix4x4 second)
    {
        return Close(first.M11, second.M11) && Close(first.M12, second.M12)
            && Close(first.M13, second.M13) && Close(first.M14, second.M14)
            && Close(first.M21, second.M21) && Close(first.M22, second.M22)
            && Close(first.M23, second.M23) && Close(first.M24, second.M24)
            && Close(first.M31, second.M31) && Close(first.M32, second.M32)
            && Close(first.M33, second.M33) && Close(first.M34, second.M34)
            && Close(first.M41, second.M41) && Close(first.M42, second.M42)
            && Close(first.M43, second.M43) && Close(first.M44, second.M44);

        static bool Close(float a, float b)
            => MathF.Abs(a - b) <= 1e-4f + 1e-4f * MathF.Max(MathF.Abs(a), MathF.Abs(b));
    }

    private static MeshData BakeMesh(LocalMeshEntry entry)
    {
        MeshData data = entry.Data;
        if (!Matrix4x4.Invert(entry.Matrix, out Matrix4x4 inverse))
            return data;

        Matrix4x4 normalMatrix = Matrix4x4.Transpose(inverse);
        var vertices = new Vertex3D[data.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            Vertex3D vertex = data.Vertices[i];
            Vector3 position = Vector3.Transform(vertex.Position, entry.Matrix);
            Vector3 normal = NormalizeOrKeep(Vector3.TransformNormal(vertex.Normal, normalMatrix));
            Vector3 tangent = NormalizeOrKeep(Vector3.TransformNormal(
                new Vector3(vertex.Tangent.X, vertex.Tangent.Y, vertex.Tangent.Z), normalMatrix));
            vertices[i] = new Vertex3D(position, normal, vertex.TexCoord, new Vector4(tangent, vertex.Tangent.W));
        }
        return data with { Vertices = [.. vertices] };
    }

    private static Vector3 NormalizeOrKeep(Vector3 value)
    {
        float length = value.Length();
        return length > 1e-5f ? value / length : value;
    }

    private static unsafe MeshData ReadLocalMesh(Silk.NET.Assimp.Mesh* mesh, bool mirrored)
    {
        var vertices = new Vertex3D[checked((int)mesh->MNumVertices)];
        for (uint i = 0; i < mesh->MNumVertices; i++)
        {
            Vertex3D vertex = ReadLocalVertex(mesh, i);
            if (mirrored)
            {
                vertex.Position = new Vector3(-vertex.Position.X, vertex.Position.Y, vertex.Position.Z);
                vertex.Normal = new Vector3(-vertex.Normal.X, vertex.Normal.Y, vertex.Normal.Z);
                vertex.Tangent = new Vector4(-vertex.Tangent.X, vertex.Tangent.Y, vertex.Tangent.Z, -vertex.Tangent.W);
            }
            vertices[i] = vertex;
        }

        var indices = new List<uint>();
        for (uint i = 0; i < mesh->MNumFaces; i++)
        {
            var face = mesh->MFaces[i];
            if (mirrored)
            {
                for (int j = (int)face.MNumIndices - 1; j >= 0; j--)
                    indices.Add(face.MIndices[j]);
            }
            else
            {
                for (uint j = 0; j < face.MNumIndices; j++)
                    indices.Add(face.MIndices[j]);
            }
        }

        AssimpString name = mesh->MName;
        return new MeshData(
            [.. vertices],
            [.. indices],
            (int)mesh->MMaterialIndex,
            name.Length > 0 ? name.AsString : null);
    }

    private static unsafe Vertex3D ReadLocalVertex(Silk.NET.Assimp.Mesh* mesh, uint index)
    {
        var position = new Vector3(
            mesh->MVertices[index].X,
            mesh->MVertices[index].Y,
            mesh->MVertices[index].Z);

        var normal = mesh->MNormals != null
            ? new Vector3(mesh->MNormals[index].X, mesh->MNormals[index].Y, mesh->MNormals[index].Z)
            : Vector3.UnitY;

        var texCoord = Vector2.Zero;
        if (mesh->MTextureCoords[0] != null)
        {
            texCoord = new Vector2(
                mesh->MTextureCoords[0][index].X,
                mesh->MTextureCoords[0][index].Y);
        }

        var tangent = new Vector4(1, 0, 0, 1);
        if (mesh->MTangents != null && mesh->MBitangents != null)
        {
            var t = new Vector3(
                mesh->MTangents[index].X,
                mesh->MTangents[index].Y,
                mesh->MTangents[index].Z);
            var b = new Vector3(
                mesh->MBitangents[index].X,
                mesh->MBitangents[index].Y,
                mesh->MBitangents[index].Z);
            float handedness = Vector3.Dot(Vector3.Cross(normal, t), b) < 0 ? -1f : 1f;
            tangent = new Vector4(t, handedness);
        }

        Vector3 tangentDirection = CoordinateSystem3D.FromYUp(new Vector3(tangent.X, tangent.Y, tangent.Z));
        return new Vertex3D(
            CoordinateSystem3D.FromYUp(position),
            CoordinateSystem3D.FromYUp(normal),
            texCoord,
            new Vector4(tangentDirection, tangent.W));
    }

    private static bool IsGeneratedName(string? name, string? path, bool isRoot)
    {
        if (string.IsNullOrWhiteSpace(name))
            return true;
        if (isRoot && (name == "ROOT" || name == "<3DSDummyRoot>"
            || (path != null && string.Equals(name, Path.GetFileName(path), StringComparison.Ordinal))))
            return true;
        if (name == "defaultobject")
            return true;
        if (name.StartsWith("3DSMesh_", StringComparison.Ordinal))
            return true;
        if (name.StartsWith("nodes[", StringComparison.Ordinal) && name.EndsWith(']') && name.Length > 7)
        {
            for (int i = 6; i < name.Length - 1; i++)
            {
                if (!char.IsAsciiDigit(name[i]))
                    return false;
            }
            return true;
        }
        return false;
    }

    private unsafe void ProcessNode(Node* node, Scene* scene)
    {
        for (uint i = 0; i < node->MNumMeshes; i++)
        {
            var meshIndex = node->MMeshes[i];
            var mesh = scene->MMeshes[meshIndex];
            ProcessMesh(mesh);
        }

        for (uint i = 0; i < node->MNumChildren; i++)
        {
            ProcessNode(node->MChildren[i], scene);
        }
    }

    private unsafe void ProcessMesh(Silk.NET.Assimp.Mesh* mesh)
    {
        var vertices = new List<Vertex3D>((int)mesh->MNumVertices);
        var indices = new List<uint>();

        for (uint i = 0; i < mesh->MNumVertices; i++)
        {
            vertices.Add(ReadVertex(mesh, i));
        }

        for (uint i = 0; i < mesh->MNumFaces; i++)
        {
            var face = mesh->MFaces[i];
            for (uint j = 0; j < face.MNumIndices; j++)
            {
                indices.Add(face.MIndices[j]);
            }
        }

        AssimpString name = mesh->MName;
        _meshDataList.Add(new MeshData(
            [.. vertices],
            [.. indices],
            (int)mesh->MMaterialIndex,
            name.Length > 0 ? name.AsString : null));
    }

    /// <summary>Reads vertex <paramref name="index"/> of <paramref name="mesh"/> into Beutl's Y-down space.</summary>
    private unsafe Vertex3D ReadVertex(Silk.NET.Assimp.Mesh* mesh, uint index)
    {
        var position = new Vector3(
            mesh->MVertices[index].X,
            mesh->MVertices[index].Y,
            mesh->MVertices[index].Z);

        var normal = mesh->MNormals != null
            ? new Vector3(mesh->MNormals[index].X, mesh->MNormals[index].Y, mesh->MNormals[index].Z)
            : Vector3.UnitY;

        var texCoord = Vector2.Zero;
        if (mesh->MTextureCoords[0] != null)
        {
            texCoord = new Vector2(
                mesh->MTextureCoords[0][index].X,
                mesh->MTextureCoords[0][index].Y);
        }

        var tangent = new Vector4(1, 0, 0, 1);
        if (mesh->MTangents != null && mesh->MBitangents != null)
        {
            var t = new Vector3(
                mesh->MTangents[index].X,
                mesh->MTangents[index].Y,
                mesh->MTangents[index].Z);
            var b = new Vector3(
                mesh->MBitangents[index].X,
                mesh->MBitangents[index].Y,
                mesh->MBitangents[index].Z);

            // Calculate handedness
            float handedness = Vector3.Dot(Vector3.Cross(normal, t), b) < 0 ? -1f : 1f;
            tangent = new Vector4(t, handedness);
        }

        // Assimp keeps the file's own up axis; turn it to Y-up, then into Beutl's Y-down space.
        Vector3 tangentDirection = Vector3.TransformNormal(new Vector3(tangent.X, tangent.Y, tangent.Z), _toYUp);
        return CoordinateSystem3D.FromYUp(new Vertex3D(
            Vector3.Transform(position, _toYUp),
            Vector3.TransformNormal(normal, _toYUp),
            texCoord,
            new Vector4(tangentDirection, tangent.W)));
    }
}
