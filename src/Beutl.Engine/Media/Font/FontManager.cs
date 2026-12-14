using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Media;

// A manager made by the constructor holds the installed fonts. Fork makes a manager that resolves the fonts loaded
// into it (LoadProjectFonts) ahead of its parent's: the host shares one manager, an open project forks it, and an
// editor forks its project's. A fork asks its parent for everything it does not hold, so it sees the installed fonts,
// the fallback order and its parent's fonts as they change, and loading fonts into it leaves its parent and siblings
// alone. A manager reads its files again when refreshed, which FontWatcher does as they change.
public sealed partial class FontManager
{
    private readonly ILogger _logger = Log.CreateLogger<FontManager>();
    private readonly Lock _gate = new();
    // The manager this one was forked from; null for one made by the constructor.
    private readonly FontManager? _parent;
    // The manager made by the constructor at the top of the forks.
    private readonly FontManager _root;
    private long _revision;
    // The fonts loaded into this manager, ahead of its parent's (a fork) or the installed ones.
    private Dictionary<FontFamily, FrozenDictionary<Typeface, SKTypeface>> _projectFonts = [];
    private WeakReference<Project>? _projectFontsOwner;
    private Dictionary<FontFamily, List<(FontCollection Collection, int Index)>> _lazyProjectFaces = [];
    private readonly HashSet<FontFamily> _reportedMissingFamilies = [];

    // The rest belongs to the root and is left empty in a fork.
    internal readonly Dictionary<FontFamily, FrozenDictionary<Typeface, SKTypeface>> _fonts = [];
    internal readonly Dictionary<FontFamily, FontName> _fontNames = [];
    // Faces read into memory (ReadFontFile), by content hash and face index. Weak, so the faces of a closed project go
    // once nothing (a fork, or text drawn with them) holds them, and a project opened again shares the live ones.
    private readonly Dictionary<string, WeakReference<SKTypeface>> _sharedFaces = [];
    private readonly FaceCache _faces = new(FreeTypeFonts.Manager);
    private FontFamily[] _fallbackFamilies = [];
    private FontFamily? _emojiFamily;
    // The faces given to RegisterFont, and what their families resolve to: those faces ahead of the installed ones.
    private readonly Dictionary<FontFamily, Dictionary<Typeface, Lazy<SKTypeface?>>> _registeredFonts = [];
    private readonly Dictionary<FontFamily, Dictionary<Typeface, Lazy<SKTypeface?>>> _deferredFonts = [];
    // macOS faces after the first of a collection, loaded with their family on its first lookup.
    private readonly Dictionary<FontFamily, List<(FontCollection Collection, int Index)>> _lazyFaces = [];
    // The faces that came from no font folder, which stay whatever happens to the files.
    private readonly List<SKTypeface> _addedFonts = [];

    public FontManager(FontConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _root = this;
        SetFontDirectories(configuration.FontDirectories);
        _files = [.. ScanFontFiles(_fontDirs).Select(MapFontFile)];
        ComposeFamilies(_files.SelectMany(file => file.Families));
        DefaultTypeface = ResolveDefaultTypeface();
    }

    private FontManager(FontManager parent)
    {
        _parent = parent;
        _root = parent._root;
        DefaultTypeface = parent.DefaultTypeface;
    }

    /// <summary>
    /// Gets a number that changes whenever the fonts this manager resolves may have changed, so that a cache of text
    /// layout or measurements can tell when to build it again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Fonts can be added, replaced or removed while Beutl runs: font files change on disk, a project's fonts are loaded
    /// or cleared, or the fallback order changes. A change to the manager this one was forked from counts too. The number
    /// can also change when nothing visible did.
    /// </para>
    /// <para>
    /// The number never decreases for one manager, but it means nothing across managers: keep the manager along with
    /// the number and compare both. Read it before resolving fonts, so that a change made meanwhile is seen next time.
    /// It can be read from any thread.
    /// </para>
    /// </remarks>
    public long Revision => Volatile.Read(ref _revision) + (_parent?.Revision ?? 0);

    /// <summary>
    /// Creates a manager that resolves the fonts loaded into it ahead of this one's, and the rest through this one.
    /// </summary>
    /// <remarks>
    /// A fork holds no installed fonts of its own, so it costs little to make. It lives as long as something holds
    /// it, such as a render or an export that captured it, even after its owner, say a closed project, lets it go.
    /// </remarks>
    public FontManager Fork() => new(this);

    // Puts together what each family resolves to from the installed files, in the order they were found, the fonts added
    // since and the registered ones. Callers hold _gate, but for the constructor.
    private void ComposeFamilies(IEnumerable<FontFamily> families)
    {
        ILookup<FontFamily, SKTypeface> faces = _files.SelectMany(file => file.Faces)
            .ToLookup(item => item.Family, item => item.Face);
        ILookup<FontFamily, LaterFace> laterFaces = _files.SelectMany(file => file.LaterFaces).ToLookup(item => item.Family);
        foreach (FontFamily family in families.Distinct())
        {
            _fonts.Remove(family);
            _fontNames.Remove(family);
            _lazyFaces.Remove(family);

            SKTypeface[] typefaces = [.. faces[family]];
            if (typefaces.Length > 0)
            {
                _fonts.Add(family, TypefaceCollection.Create(typefaces));
                TryRegisterFontName(family, typefaces[0]);
            }

            foreach (LaterFace later in laterFaces[family])
            {
                AddLazyFace(_lazyFaces, family, later.Collection, later.Index);
                if (later.Name is not null) _fontNames.TryAdd(family, later.Name);
            }

            foreach (SKTypeface added in _addedFonts.Where(face => face.FamilyName == family.Name))
                AddFont(added);

            ComposeDeferredFonts(family);
        }
    }

    private void TryRegisterFontName(FontFamily family, SKTypeface typeface)
    {
        // The OpenType 'name' table.
        const uint NameTableTag = 0x6E616D65;

        try
        {
            byte[]? buffer = typeface.GetTableData(NameTableTag);
            using var ms = new MemoryStream(buffer);
            var fontName = FontName.ReadFontName(ms);
            _fontNames.Add(family, fontName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read font name from {FontFamily}", family);
        }
    }

    private Typeface ResolveDefaultTypeface()
    {
        SKTypeface sk = OperatingSystem.IsLinux() ? DefaultFontResolver.Resolve() : SKTypeface.Default;
        Typeface typeface = Typeface.FromSKTypeface(sk);
        if (!AddLastingFont(sk) && !ReferenceEquals(sk, SKTypeface.Default))
            sk.Dispose();
        return typeface;
    }

    public IEnumerable<FontFamily> FontFamilies
    {
        get
        {
            // Dictionary はスレッドセーフでない。AddFont と並行して列挙すると
            // 内部状態が壊れて無限ループや null 例外になり得るのでスナップショットを返す。
            if (_parent is not null)
            {
                FontFamily[] own;
                lock (_gate)
                    own = [.. _projectFonts.Keys, .. _lazyProjectFaces.Keys];
                return own.Concat(_parent.FontFamilies).Distinct().ToArray();
            }

            lock (_gate)
            {
                return _fonts.Keys.Concat(_projectFonts.Keys).Concat(_deferredFonts.Keys)
                    .Concat(_lazyFaces.Keys).Concat(_lazyProjectFaces.Keys).Distinct().ToArray();
            }
        }
    }

    public int FontFamilyCount => FontFamilies.Count();

    public Typeface DefaultTypeface { get; }

    internal FontName? GetFontName(FontFamily family)
    {
        if (_parent is not null)
            return _parent.GetFontName(family);

        lock (_gate)
        {
            return _fontNames.GetValueOrDefault(family);
        }
    }

    // The fallback order belongs to the root, so every fork falls back alike.
    internal void SetFallbackFonts(IEnumerable<FontFamily> families, FontFamily? emojiFamily)
    {
        if (_parent is not null)
        {
            _root.SetFallbackFonts(families, emojiFamily);
            return;
        }

        FontFamily[] fallbackFamilies = families.Distinct().ToArray();
        lock (_gate)
        {
            if (_fallbackFamilies.SequenceEqual(fallbackFamilies) && _emojiFamily == emojiFamily)
                return;

            _fallbackFamilies = fallbackFamilies;
            _emojiFamily = emojiFamily;
            Interlocked.Increment(ref _revision);
        }

        RaiseChanged();
    }

    internal (FontFamily[] Families, FontFamily? Emoji) GetFallbackFamilies()
    {
        if (_parent is not null)
            return _root.GetFallbackFamilies();

        lock (_gate)
        {
            // The array is replaced as a unit by SetFallbackFonts and is never mutated.
            return (_fallbackFamilies, _emojiFamily);
        }
    }

    internal void RegisterFont(Typeface typeface, Func<Stream> openStream)
    {
        if (_parent is not null)
        {
            _root.RegisterFont(typeface, openStream);
            return;
        }

        lock (_gate)
        {
            if (!_registeredFonts.TryGetValue(typeface.FontFamily, out var registered))
                _registeredFonts.Add(typeface.FontFamily, registered = []);
            registered[typeface] = new Lazy<SKTypeface?>(() => LoadRegisteredFont(typeface, openStream));
            ComposeDeferredFonts(typeface.FontFamily);
            Interlocked.Increment(ref _revision);
        }

        RaiseChanged();
    }

    // The pinned bundled face takes precedence over an installed duplicate, without
    // opening its stream until requested. Other styles in the family remain available. Callers hold _gate.
    private void ComposeDeferredFonts(FontFamily family)
    {
        if (!_registeredFonts.TryGetValue(family, out var registered))
            return;

        var fonts = new Dictionary<Typeface, Lazy<SKTypeface?>>(registered);
        if (_fonts.TryGetValue(family, out var loaded))
        {
            foreach (var entry in loaded)
                fonts.TryAdd(entry.Key, new Lazy<SKTypeface?>(() => entry.Value));
        }

        _deferredFonts[family] = fonts;
    }

    private SKTypeface? LoadRegisteredFont(Typeface typeface, Func<Stream> openStream)
    {
        SKTypeface? face;
        try
        {
            using Stream stream = openStream();
            face = SKTypeface.FromStream(stream);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load registered font {FontFamily}", typeface.FontFamily);
            return null;
        }
        if (face is null)
            return null;
        if (face.FamilyName != typeface.FontFamily.Name)
        {
            face.Dispose();
            return null;
        }
        if (!AddFont(face, typeface.Weight, replaceExisting: true))
            face.Dispose();
        // Materializing a catalog entry does not change font selection, so leave Revision alone.
        return _fonts[typeface.FontFamily].Get(typeface);
    }

    internal bool TryResolveSkia(Typeface typeface, out SKTypeface face)
        => TryResolveSkia(typeface, [], out face);

    internal bool TryResolveSkia(Typeface typeface, ReadOnlySpan<FontVariationCoordinate> variations, out SKTypeface face)
    {
        lock (_gate)
        {
            if (TryResolveTypeface(typeface, out face!))
            {
                face = _root._faces.Get(face, typeface.Weight, variations);
                return true;
            }
            return false;
        }
    }

    // The face a typeface resolves to as a standalone font, for UI that draws it through another font stack;
    // null for an unregistered family.
    internal byte[]? CopyFontData(Typeface typeface)
    {
        SKTypeface face;
        lock (_gate)
        {
            if (!TryResolveTypeface(typeface, out face))
                return null;
        }

        // The face is held here, so its data is read outside the gate.
        using SKStreamAsset? stream = face.OpenStream(out int index);
        using SKData? data = stream is null ? null : SKData.Create(stream);
        if (data is null)
            return null;
        // A face of a collection is copied alone, without the faces it shares the file with.
        return data.AsSpan().StartsWith("ttcf"u8) ? FontCollection.CopyFace(data.AsSpan(), index) : data.ToArray();
    }

    public void LoadProjectFonts(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        lock (_refreshGate)
        {
            _projectDirectory = project.Uri is { IsFile: true } uri ? Path.GetDirectoryName(uri.LocalPath) : null;
            _projectFontsOwner = new WeakReference<Project>(project);
            SetProjectFonts(ReadProjectFonts());
        }

        RaiseChanged();
    }

    public void ClearProjectFonts(Project? expectedProject = null)
    {
        lock (_refreshGate)
        {
            if (expectedProject is not null
                && (_projectFontsOwner is null || !_projectFontsOwner.TryGetTarget(out Project? owner)
                    || !ReferenceEquals(owner, expectedProject)))
                return;
            _projectDirectory = null;
            _projectFontsOwner = null;
            SetProjectFonts([]);
        }

        RaiseChanged();
    }

    // Adds an installed font, which every fork shares.
    public void AddFont(Stream stream)
    {
        if (_parent is not null)
        {
            _root.AddFont(stream);
            return;
        }

        SKTypeface? typeface = SKTypeface.FromStream(stream);
        if (typeface == null) return;
        // 重複登録された SKTypeface は AddFont 側で false が返るので、
        // 戻り値を無視せず必ず Dispose する。
        if (!AddLastingFont(typeface))
        {
            typeface.Dispose();
        }
        else
        {
            Interlocked.Increment(ref _revision);
            RaiseChanged();
        }
    }

    private bool AddLastingFont(SKTypeface typeface)
    {
        lock (_gate)
        {
            if (!AddFont(typeface))
                return false;
            _addedFonts.Add(typeface);
            return true;
        }
    }

    private bool AddFont(SKTypeface typeface, FontWeight? weight = null, bool replaceExisting = false)
    {
        string familyName = typeface.FamilyName;
        var fontFamily = new FontFamily(familyName);
        var tf = new Typeface(fontFamily, typeface.FontSlant.ToFontStyle(), weight ?? (FontWeight)typeface.FontWeight);

        lock (_gate)
        {
            ref FrozenDictionary<Typeface, SKTypeface>? value
                = ref CollectionsMarshal.GetValueRefOrAddDefault(_fonts, fontFamily, out bool exists);

            if (exists)
            {
                if (!value!.ContainsKey(tf) || replaceExisting)
                {
                    // Replaced faces can still be held by renderers; keep their handles alive.
                    value = value.Where(entry => entry.Key != tf).Append(new(tf, typeface))
                        .ToFrozenDictionary();
                    if (_deferredFonts.TryGetValue(fontFamily, out var deferred))
                        deferred[tf] = new Lazy<SKTypeface?>(() => typeface);
                    return true;
                }
                else
                {
                    return false;
                }
            }
            else
            {
                value = new Dictionary<Typeface, SKTypeface> { [tf] = typeface }.ToFrozenDictionary();
                if (_deferredFonts.TryGetValue(fontFamily, out var deferred))
                    deferred[tf] = new Lazy<SKTypeface?>(() => typeface);
                return true;
            }
        }
    }

    public static IEnumerable<SKTypeface> OpenFontFaces(string file)
    {
        int count = GetFontFaceCount(file);
        FontCollection? collection = null;
        for (int index = 0; index < count; index++)
        {
            SKTypeface? face = index == 0 || !OperatingSystem.IsMacOS()
                ? SKTypeface.FromFile(file, index)
                : (collection ??= new FontCollection(file)).LoadCopy(index);
            if (face is not null) yield return face;
        }
    }

    // The family of every face of a file; on macOS later faces are named from their tables instead of copied.
    internal static IEnumerable<string> ReadFamilyNames(string file)
    {
        int count = GetFontFaceCount(file);
        for (int index = 0; index < (OperatingSystem.IsMacOS() ? Math.Min(count, 1) : count); index++)
        {
            using SKTypeface? face = SKTypeface.FromFile(file, index);
            if (face is not null) yield return face.FamilyName;
        }

        if (count > 1 && OperatingSystem.IsMacOS())
        {
            using FileStream stream = File.OpenRead(file);
            foreach ((_, string family, _) in FontCollection.ReadLaterFamilies(stream, count))
                yield return family;
        }
    }

    private static int GetFontFaceCount(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            Span<byte> header = stackalloc byte[12];
            return GetFontFaceCount(header[..stream.Read(header)], stream.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static int GetFontFaceCount(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 12 || !header[..4].SequenceEqual("ttcf"u8)) return 1;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return count > 0 && count <= 1024 && 12L + count * 4 <= length ? (int)count : 0;
    }

    // Every manager of a root shares the faces of the same file while any of them, or text drawn with them, holds them.
    private SKTypeface? LoadSharedFace(string hash, int index, Func<SKTypeface?> load)
    {
        string key = hash + ":" + index;
        Dictionary<string, WeakReference<SKTypeface>> cache = _root._sharedFaces;
        lock (cache)
        {
            if (cache.TryGetValue(key, out WeakReference<SKTypeface>? cached) && cached.TryGetTarget(out SKTypeface? live))
                return live;
            SKTypeface? face = load();
            if (face is not null)
            {
                // Entries of faces that went are dropped as faces are added, so the cache does not grow with them.
                if (cache.Count > 0 && cache.Count % 64 == 0)
                {
                    foreach ((string staleKey, WeakReference<SKTypeface> stale) in cache)
                    {
                        if (!stale.TryGetTarget(out _))
                            cache.Remove(staleKey);
                    }
                }

                cache[key] = new WeakReference<SKTypeface>(face);
            }
            return face;
        }
    }

    private static void AddLazyFace(
        Dictionary<FontFamily, List<(FontCollection Collection, int Index)>> lazyFaces,
        FontFamily family, FontCollection collection, int index)
    {
        if (!lazyFaces.TryGetValue(family, out var faces))
            lazyFaces[family] = faces = [];
        faces.Add((collection, index));
    }

    // Loads the lazy faces of the family with their own keys. Callers hold _gate.
    private void LoadLazyFaces(FontFamily family)
    {
        if (_lazyProjectFaces.Remove(family, out var projectFaces))
        {
            foreach (IGrouping<string, SKTypeface> loaded in projectFaces
                         .Select(lazy => LoadLazyFace(lazy.Collection, lazy.Index))
                         .OfType<SKTypeface>()
                         .GroupBy(face => face.FamilyName))
            {
                var loadedFamily = new FontFamily(loaded.Key);
                SKTypeface[] known = _projectFonts.TryGetValue(loadedFamily, out var existing) ? [.. existing.Values] : [];
                _projectFonts[loadedFamily] = TypefaceCollection.Create([.. known, .. loaded]);
            }
        }

        if (_lazyFaces.Remove(family, out var faces))
        {
            foreach ((FontCollection collection, int index) in faces)
            {
                // A shared face can be in use elsewhere.
                if (LoadLazyFace(collection, index) is { } face && !AddFont(face) && collection.Hash is null)
                    face.Dispose();
            }
        }
    }

    private SKTypeface? LoadLazyFace(FontCollection collection, int index)
    {
        try
        {
            return collection.Hash is { } hash
                ? LoadSharedFace(hash, index, () => collection.LoadCopy(index))
                : collection.LoadCopy(index);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Failed to load font from {File}", collection.File);
            return null;
        }
    }

    public ImmutableArray<Typeface> GetTypefaces(FontFamily fontFamily)
    {
        lock (_gate)
        {
            LoadLazyFaces(fontFamily);
            if (_projectFonts.TryGetValue(fontFamily, out var project))
                return project.Keys;
            if (_parent is not null)
                return _parent.GetTypefaces(fontFamily);
            if (_deferredFonts.TryGetValue(fontFamily, out var deferred))
                return [.. deferred.Keys];
            return _fonts.TryGetValue(fontFamily, out var value) ? value.Keys : [];
        }
    }

    internal SKTypeface ResolveSkia(Typeface typeface) => ResolveSkia(typeface, []);

    internal SKTypeface ResolveSkia(Typeface typeface, ReadOnlySpan<FontVariationCoordinate> variations)
    {
        lock (_gate)
        {
            // An unregistered family is ordinary input (uninstalled font, or a subfamily name such
            // as "Inter 28pt"), so this runs inside the render pass and must not throw.
            if (TryResolveTypeface(typeface, out SKTypeface? face))
            {
                return _root._faces.Get(face, typeface.Weight, variations);
            }

            // ToSkia() runs per text layout, so an unregistered family in a multi-frame render
            // would log once per frame per layout; report each missing family once.
            if (_reportedMissingFamilies.Add(typeface.FontFamily))
            {
                _logger.LogWarning(
                    "Font family '{FontFamily}' is not registered; falling back to '{Fallback}'",
                    typeface.FontFamily.Name,
                    DefaultTypeface.FontFamily.Name);
            }

            return TryResolveTypeface(new Typeface(DefaultTypeface.FontFamily, typeface.Style, typeface.Weight), out var fallback)
                ? _root._faces.Get(fallback, typeface.Weight, variations)
                : _root._faces.GetRenderFace(SKTypeface.Default);
        }
    }

    // Test-only (via InternalsVisibleTo): the face a registered typeface renders with.
    internal SKTypeface GetRenderFace(SKTypeface typeface)
    {
        return _root._faces.GetRenderFace(typeface);
    }

    // Callers hold _gate. A fork asks its parent, under the parent's gate, for a family it does not hold.
    private bool TryResolveTypeface(Typeface typeface, out SKTypeface face)
    {
        LoadLazyFaces(typeface.FontFamily);
        if (_projectFonts.TryGetValue(typeface.FontFamily, out var project))
        {
            face = project.Get(typeface);
            return true;
        }
        if (_parent is not null)
        {
            lock (_parent._gate)
                return _parent.TryResolveTypeface(typeface, out face);
        }
        if (_deferredFonts.TryGetValue(typeface.FontFamily, out var deferred)
            && deferred.Get(typeface).Value is { } loaded)
        {
            face = loaded;
            return true;
        }
        if (_fonts.TryGetValue(typeface.FontFamily, out var fonts))
        {
            face = fonts.Get(typeface);
            return true;
        }
        face = null!;
        return false;
    }

    public bool IsRegistered(FontFamily fontFamily)
    {
        lock (_gate)
        {
            if (_projectFonts.ContainsKey(fontFamily) || _lazyProjectFaces.ContainsKey(fontFamily))
                return true;
            if (_parent is not null)
                return _parent.IsRegistered(fontFamily);
            return _fonts.ContainsKey(fontFamily) || _deferredFonts.ContainsKey(fontFamily) || _lazyFaces.ContainsKey(fontFamily);
        }
    }
}

// Maps a matched typeface to the face text draws with. Entries are keyed weakly by the matched typeface, so the faces
// made for fonts a closed project loaded go with them, and variation instances are held weakly and bounded (see
// VariationInstances), so animating a variable axis cannot grow this cache without limit. Shared by a root and its
// forks, so it locks for itself.
internal sealed class FaceCache(SKFontManager? manager)
{
    private static readonly SKFourByteTag s_weightTag = new('w', 'g', 'h', 't');

    private readonly Lock _gate = new();
    private readonly ConditionalWeakTable<SKTypeface, SKTypeface> _renderFaces = new();
    private readonly ConditionalWeakTable<SKTypeface, VariationInstances> _variations = new();

    public SKTypeface Get(SKTypeface typeface, FontWeight weight)
        => Get(typeface, weight, []);

    public SKTypeface Get(SKTypeface typeface, FontWeight weight, ReadOnlySpan<FontVariationCoordinate> variations)
    {
        lock (_gate) return InstantiateVariations(GetRenderFaceCore(typeface), weight, variations);
    }

    // On Windows the face is FreeType's, created from the same font data (see FreeTypeFonts); without a manager it is
    // the typeface itself.
    public SKTypeface GetRenderFace(SKTypeface typeface)
    {
        lock (_gate) return GetRenderFaceCore(typeface);
    }

    private SKTypeface GetRenderFaceCore(SKTypeface typeface)
    {
        if (manager is null)
        {
            return typeface;
        }

        if (!_renderFaces.TryGetValue(typeface, out SKTypeface? face))
        {
            // CreateTypeface takes the stream over. A font the manager cannot open keeps drawing as is.
            SKStreamAsset? stream = typeface.OpenStream(out int index);
            face = (stream is null ? null : manager.CreateTypeface(stream, index)) ?? typeface;
            _renderFaces.Add(typeface, face);
        }

        return face;
    }

    // A variable font registers once, as its default instance, so every weight resolves to that instance.
    // Move the matched typeface to the requested variation position instead: explicit coordinates (from font
    // variation settings or the animatable weight/width values, already merged by the caller) win, and the
    // FontWeight applies to wght when no wght coordinate was requested. A typeface without variation axes, or
    // already at the requested position, is returned as is, so static fonts are untouched.
    private SKTypeface InstantiateVariations(SKTypeface typeface, FontWeight weight,
        ReadOnlySpan<FontVariationCoordinate> variations)
    {
        SKFontVariationAxis[] axes = typeface.VariationDesignParameters;
        if (axes.Length == 0)
        {
            return typeface;
        }

        var requested = new Dictionary<SKFourByteTag, float>();
        foreach (FontVariationCoordinate coordinate in variations)
        {
            if (float.IsFinite(coordinate.Value)
                && FontTag.TryToFourByteTag(coordinate.Tag, out SKFourByteTag requestedTag))
                requested[requestedTag] = coordinate.Value;
        }

        if (!requested.ContainsKey(s_weightTag))
            requested[s_weightTag] = (float)weight;

        // A typeface created at a named instance sits at that instance rather than the axis defaults.
        var current = new Dictionary<SKFourByteTag, float>();
        foreach (SKFontVariationPositionCoordinate coordinate in typeface.VariationDesignPosition)
        {
            current[coordinate.Axis] = coordinate.Value;
        }

        // Skia clamps to each axis as well; clamping first keeps a single instance per rendered position, so
        // weights past the axis end (UltraBlack on a 900-max font) share the instance at the end.
        var position = new SKFontVariationPositionCoordinate[axes.Length];
        bool changed = false;
        for (int i = 0; i < axes.Length; i++)
        {
            SKFontVariationAxis axis = axes[i];
            float currentValue = current.GetValueOrDefault(axis.Tag, axis.Default);
            float effectiveValue = requested.TryGetValue(axis.Tag, out float requestedValue)
                ? Math.Clamp(requestedValue, axis.Min, axis.Max)
                : currentValue;
            position[i] = new SKFontVariationPositionCoordinate { Axis = axis.Tag, Value = effectiveValue };
            changed |= effectiveValue != currentValue;
        }

        if (!changed)
        {
            return typeface;
        }

        VariationInstances instances = _variations.GetValue(typeface, static _ => new VariationInstances());
        var signature = new System.Text.StringBuilder();
        foreach (SKFontVariationPositionCoordinate coordinate in position)
        {
            signature.Append(((uint)coordinate.Axis).ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
            signature.Append(':');
            signature.Append(coordinate.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            signature.Append(';');
        }

        string key = signature.ToString();
        if (instances.Faces.TryGetValue(key, out WeakReference<SKTypeface>? cached)
            && cached.TryGetTarget(out SKTypeface? instance))
        {
            instances.Touch(key);
            return instance;
        }

        instance = typeface.Clone(position) ?? typeface;
        instances.Add(key, instance);
        return instance;
    }

    // A typeface's variation instances by their full design position, held weakly and bounded. Animating the weight
    // or width sweeps a continuum of positions; holding every clone here would also pin its HarfBuzz face in
    // TextShaper forever. A clone lives as long as its caller (a layout, a font) holds it, so repeated lookups for a
    // live position return the same instance, while one nobody holds is collected with its HarfBuzz face and pruned
    // on the next insert. The cap bounds the entries even while many are live: eviction only drops the cache entry,
    // never an instance a caller still holds. Accessed under FaceCache's gate.
    private sealed class VariationInstances
    {
        private const int MaxInstances = 64;

        // Least-recently-used first; kept in step with Faces.
        private readonly List<string> _order = [];

        public Dictionary<string, WeakReference<SKTypeface>> Faces { get; } = [];

        public void Touch(string key)
        {
            _order.Remove(key);
            _order.Add(key);
        }

        public void Add(string key, SKTypeface instance)
        {
            Faces[key] = new WeakReference<SKTypeface>(instance);
            Touch(key);
            Prune();
        }

        private void Prune()
        {
            // Drop instances no caller holds any more before evicting live ones.
            for (int i = _order.Count - 1; i >= 0; i--)
            {
                if (!Faces[_order[i]].TryGetTarget(out _))
                {
                    Faces.Remove(_order[i]);
                    _order.RemoveAt(i);
                }
            }

            while (Faces.Count > MaxInstances)
            {
                Faces.Remove(_order[0]);
                _order.RemoveAt(0);
            }
        }
    }
}

internal static class TypefaceCollection
{
    public static FrozenDictionary<Typeface, SKTypeface> Create(SKTypeface[] typefaces)
    {
        // Two files can describe the same family/style/weight — a material package
        // shipping a font the system already has, say — and ToFrozenDictionary throws on
        // a duplicate key, which would take out the whole FontManager initializer.
        var map = new Dictionary<Typeface, SKTypeface>(typefaces.Length);
        foreach (SKTypeface typeface in typefaces)
        {
            map.TryAdd(Typeface.FromSKTypeface(typeface), typeface);
        }

        return map.ToFrozenDictionary();
    }

    public static TValue Get<TValue>(this IReadOnlyDictionary<Typeface, TValue> typefaces, Typeface key)
    {
        if (typefaces.TryGetValue(key, out TValue? typeface))
        {
            return typeface;
        }

        int initialWeight = (int)key.Weight;

        int weight = (int)key.Weight;

        weight -= weight % 50; // make sure we start at a full weight

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < initialWeight; j += 50)
            {
                if (weight - j >= 100)
                {
                    if (typefaces.TryGetValue(new Typeface(key.FontFamily, (FontStyle)i, (FontWeight)(weight - j)), out typeface))
                    {
                        return typeface;
                    }
                }

                if (weight + j > 900)
                {
                    continue;
                }

                if (typefaces.TryGetValue(new Typeface(key.FontFamily, (FontStyle)i, (FontWeight)(weight + j)), out typeface))
                {
                    return typeface;
                }
            }
        }

        //Nothing was found so we try to get a regular typeface.
        return typefaces.TryGetValue(new Typeface(key.FontFamily), out typeface) ? typeface : typefaces.Values.First();
    }
}
