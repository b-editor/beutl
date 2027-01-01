using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.Editor.Services;

internal sealed record LibraryElementCategory(LibraryEffectCategory Category, IReadOnlyList<LibraryItem> Items);

// The categories in which the library shows what goes on the timeline. The library itself lists most built-in objects
// without a group, which keeps the menus of the timeline flat. What an extension registers in a group has that group as its
// category, and the rest goes to the end.
internal static class LibraryElementCategories
{
    private const string Prefix = "Beutl.Library.Elements.";

    private static readonly string[] s_effectFormats =
    [
        KnownLibraryItemFormats.FilterEffect,
        KnownLibraryItemFormats.AudioEffect,
        KnownLibraryItemFormats.ClipTransition,
        KnownLibraryItemFormats.Transform,
        KnownLibraryItemFormats.Easing,
        KnownLibraryItemFormats.GraphNode,
    ];

    public static IReadOnlyList<LibraryElementCategory> Collect(IReadOnlyList<LibraryItem> items)
    {
        Bucket[] builtIn =
        [
            new(Prefix + "Shapes", Strings.Library_Shapes,
                typeof(EllipseShape), typeof(RectShape), typeof(RoundedRectShape), typeof(GeometryShape)),
            new(Prefix + "TextAndMedia", Strings.Library_TextAndMedia,
                typeof(TextBlock), typeof(SourceVideo), typeof(SourceImage), typeof(SourceSound), typeof(HtmlClip)),
            new(Prefix + "Generators", Strings.Library_Generators,
                typeof(ParticleEmitter), typeof(AudioWaveformDrawable), typeof(AudioSpectrumDrawable),
                typeof(AudioSpectrogramDrawable), typeof(NodeGraphDrawable), typeof(CSharpScriptDrawable))
            {
                GroupId = KnownLibraryGroupIds.AudioVisualizer,
            },
            new(Prefix + "ThreeD", GraphicsStrings.LibraryGroup3D) { GroupId = KnownLibraryGroupIds.ThreeD },
            new(Prefix + "GroupsAndReferences", Strings.Library_GroupsAndReferences,
                typeof(DrawableGroup), typeof(SoundGroup), typeof(SourceBackdrop), typeof(DrawableDecorator),
                typeof(DrawableTimeController), typeof(SceneDrawable), typeof(SceneSound)),
        ];
        var groups = new List<(LibraryEffectCategory Category, List<LibraryItem> Items)>();
        var others = new List<LibraryItem>();
        Walk(items, null);

        return
        [
            .. builtIn
                .Where(bucket => bucket.Items.Count > 0)
                .Select(bucket => new LibraryElementCategory(
                    new LibraryEffectCategory(bucket.Id, bucket.Title, null),
                    [.. bucket.Items.OrderBy(entry => entry.Order).Select(entry => entry.Item)])),
            .. groups.Select(group => new LibraryElementCategory(group.Category, group.Items)),
            .. others.Count > 0
                ? [new LibraryElementCategory(new LibraryEffectCategory(null, Strings.Others, null), others)]
                : Array.Empty<LibraryElementCategory>(),
        ];

        void Walk(IReadOnlyList<LibraryItem> list, GroupLibraryItem? parent)
        {
            foreach (LibraryItem item in list)
            {
                if (item is GroupLibraryItem group)
                {
                    Walk(group.Items, parent ?? group);
                }
                else if (IsOffered(item) && FindType(item) is { } type)
                {
                    Add(item, type, parent);
                }
            }
        }

        void Add(LibraryItem item, Type type, GroupLibraryItem? parent)
        {
            foreach (Bucket bucket in builtIn)
            {
                int order = Array.IndexOf(bucket.Types, type);
                // An extension can offer a type of the editor in a group of its own, such as a text with a style.
                if (parent == null ? order < 0 : bucket.GroupId == null || bucket.GroupId != parent.Id)
                    continue;

                bucket.Items.Add((order < 0 ? int.MaxValue : order, item));
                return;
            }

            if (parent == null)
            {
                others.Add(item);
                return;
            }

            var category = new LibraryEffectCategory(parent.Id, parent.DisplayName, parent.Description);
            int index = groups.FindIndex(group => group.Category.Key == category.Key);
            if (index < 0)
                groups.Add((category, [item]));
            else
                groups[index].Items.Add(item);
        }
    }

    // Whether the editor lists the item among what can be added. A group hands the layers below it on by itself, so nobody has
    // to add a portal. It stays in the library for agents.
    public static bool IsOffered(LibraryItem item) => FindType(item) != typeof(PortalObject);

    // What the item puts on the timeline, or else the first thing it offers, such as a brush, which only a drag can use.
    // Null for what the other tabs of the library show.
    public static Type? FindType(LibraryItem item)
    {
        return item switch
        {
            SingleTypeLibraryItem single when !s_effectFormats.Contains(single.Format) => single.ImplementationType,
            MultipleTypeLibraryItem multiple when multiple.Types.TryGetValue(KnownLibraryItemFormats.EngineObject, out Type? type) => type,
            MultipleTypeLibraryItem multiple when !multiple.Types.Keys.Any(s_effectFormats.Contains) => multiple.Types.Values.FirstOrDefault(),
            _ => null,
        };
    }

    private sealed class Bucket(string id, string title, params Type[] types)
    {
        public string Id { get; } = id;

        public string Title { get; } = title;

        public Type[] Types { get; } = types;

        public string? GroupId { get; init; }

        public List<(int Order, LibraryItem Item)> Items { get; } = [];
    }
}
