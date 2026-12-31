using System.Reflection;
using Beutl.Engine;

namespace Beutl.Editor.Services.LibraryThumbnails;

/// <summary>
/// How the library's moving thumbnails show each type: the values a filter effect, a transition or an object is set to,
/// and the values that move while the thumbnail plays.
/// </summary>
/// <remarks>
/// <para>
/// A filter effect plays over the project's content, such as the frame the preview shows or the object it is added to,
/// and a transition between the project's clips; where there is no content, over the
/// <see cref="LibraryThumbnailSample">sample picture</see> its recipe picks and between sample clips. A type without a
/// recipe plays with its default values over the landscape, and many effects change nothing at theirs, so an extension
/// registers a recipe for each of its effects when it loads. A recipe of an unloaded assembly is removed with it.
/// </para>
/// <para>
/// An object of the timeline, such as a shape or a solid, is shown alone in a frame of 1920 x 1080 units. The library
/// shows an icon for one without a recipe.
/// </para>
/// </remarks>
public static class LibraryThumbnailRecipes
{
    private static readonly Lock s_lock = new();
    private static readonly Dictionary<Type, Recipe> s_recipes = [];

    static LibraryThumbnailRecipes()
    {
        TypeUnloadNotifier.TypesUnloading += OnTypesUnloading;
    }

    /// <summary>
    /// Raised after recipes are registered or removed, on the thread that changed them, with the types whose
    /// thumbnails changed.
    /// </summary>
    public static event Action<IReadOnlyList<Type>>? Changed;

    /// <summary>
    /// Sets how the thumbnail of <typeparamref name="T"/> is shown, replacing any recipe registered before. A filter
    /// effect is shown on the landscape where there is no content.
    /// </summary>
    /// <param name="recipe">
    /// Called with a new instance each time the thumbnail is drawn, before its first frame. It sets the values to
    /// show, and makes values move through <see cref="LibraryThumbnailContext.Animate"/>.
    /// </param>
    public static void Register<T>(Action<T, LibraryThumbnailContext> recipe)
        where T : EngineObject
    {
        Register(LibraryThumbnailSample.Landscape, recipe);
    }

    /// <summary>
    /// Sets how the thumbnail of <typeparamref name="T"/> is shown, and the sample picture a filter effect is shown on
    /// where there is no content, replacing any recipe registered before.
    /// </summary>
    /// <param name="sample">
    /// The sample picture that shows the effect best. A transition goes between sample clips of its own, whatever
    /// this is.
    /// </param>
    /// <param name="recipe">
    /// Called with a new instance each time the thumbnail is drawn, before its first frame. It sets the values to
    /// show, and makes values move through <see cref="LibraryThumbnailContext.Animate"/>.
    /// </param>
    public static void Register<T>(LibraryThumbnailSample sample, Action<T, LibraryThumbnailContext> recipe)
        where T : EngineObject
        => Register(sample, needsCutOut: false, recipe);

    // An effect that needs a cut-out changes nothing to see on a picture that fills the frame, as a shadow around it.
    internal static void Register<T>(LibraryThumbnailSample sample, bool needsCutOut, Action<T, LibraryThumbnailContext> recipe)
        where T : EngineObject
        => Register(sample, needsCutOut, sampleOnly: false, recipe);

    // An effect whose recipe shows it on a picture of its own, whatever the project has, such as one that stands in for a model.
    internal static void Register<T>(
        LibraryThumbnailSample sample, bool needsCutOut, bool sampleOnly, Action<T, LibraryThumbnailContext> recipe)
        where T : EngineObject
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (!Enum.IsDefined(sample))
            throw new ArgumentOutOfRangeException(nameof(sample), sample, null);

        lock (s_lock)
        {
            s_recipes[typeof(T)] = new Recipe(
                recipe.Method.Module, sample, needsCutOut, (obj, context) => recipe((T)obj, context), sampleOnly);
        }

        Changed?.Invoke([typeof(T)]);
    }

    /// <summary>Removes the recipe of <typeparamref name="T"/>, so its thumbnail shows its default values.</summary>
    public static bool Unregister<T>()
        where T : EngineObject
    {
        bool removed;
        lock (s_lock)
        {
            removed = s_recipes.Remove(typeof(T));
        }

        if (removed)
            Changed?.Invoke([typeof(T)]);

        return removed;
    }

    internal static Recipe? Find(Type type)
    {
        lock (s_lock)
        {
            return s_recipes.GetValueOrDefault(type);
        }
    }

    // Drops the recipes for the unloading types and those an unloading assembly wrote, which would keep it loaded.
    private static void OnTypesUnloading(Type[] types)
    {
        var assemblies = types.Select(type => type.Assembly).ToHashSet();
        var removed = new List<Type>();
        lock (s_lock)
        {
            foreach ((Type type, Recipe recipe) in s_recipes.ToArray())
            {
                if (assemblies.Contains(type.Assembly) || assemblies.Contains(recipe.Module.Assembly))
                {
                    s_recipes.Remove(type);
                    removed.Add(type);
                }
            }
        }

        if (removed.Count > 0)
            Changed?.Invoke(removed);
    }

    // The module is the one whose code the recipe runs, so a new build of it draws the thumbnail again.
    internal sealed record Recipe(
        Module Module, LibraryThumbnailSample Sample, bool NeedsCutOut, Action<EngineObject, LibraryThumbnailContext> Apply,
        bool SampleOnly = false);
}
