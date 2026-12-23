using Beutl.Audio.Effects;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// The ducking effects under a scene, kept by its root's notifications so that a layer edit does not walk the scene.
internal sealed class SceneDuckingEffects : IDisposable
{
    private readonly Lock _lock = new();
    private readonly HashSet<DuckingEffect> _effects = new(ReferenceEqualityComparer.Instance);
    private readonly Scene _scene;
    private readonly IHierarchicalRoot _root;

    public SceneDuckingEffects(Scene scene, IHierarchicalRoot root)
    {
        _scene = scene;
        _root = root;
        root.DescendantAttached += OnAttached;
        root.DescendantDetached += OnDetached;
        lock (_lock)
            _effects.UnionWith(scene.EnumerateAllChildren<DuckingEffect>());
    }

    public bool Follows(Scene scene, IHierarchicalRoot root)
        => ReferenceEquals(scene, _scene) && ReferenceEquals(root, _root);

    public bool Reads(Guid layerId)
    {
        lock (_lock)
            return Reads(_effects, layerId);
    }

    public static bool Reads(IEnumerable<DuckingEffect> effects, Guid layerId)
        => effects.Any(effect => effect.SourceLayers.Any(source => source.Id == layerId));

    public void Dispose()
    {
        _root.DescendantAttached -= OnAttached;
        _root.DescendantDetached -= OnDetached;
    }

    // The root reports every object of the application, so only those under this scene are kept.
    private void OnAttached(object? sender, IHierarchical descendant)
    {
        if (descendant is DuckingEffect effect && ReferenceEquals(effect.FindHierarchicalParent<Scene>(), _scene))
        {
            lock (_lock)
                _effects.Add(effect);
        }
    }

    private void OnDetached(object? sender, IHierarchical descendant)
    {
        if (descendant is DuckingEffect effect)
        {
            lock (_lock)
                _effects.Remove(effect);
        }
    }
}
