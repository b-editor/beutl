using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.Helpers;

internal static class EasingItems
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(EasingItems));

    // The editor orders the easing families from gentle to pronounced.
    private static readonly Type[] s_builtInTypes =
    [
        typeof(LinearEasing),
        typeof(SplineEasing),
        typeof(SpringEasing),
        typeof(HoldEasing),
        typeof(SineEaseIn),
        typeof(SineEaseOut),
        typeof(SineEaseInOut),
        typeof(QuadraticEaseIn),
        typeof(QuadraticEaseOut),
        typeof(QuadraticEaseInOut),
        typeof(CubicEaseIn),
        typeof(CubicEaseOut),
        typeof(CubicEaseInOut),
        typeof(QuarticEaseIn),
        typeof(QuarticEaseOut),
        typeof(QuarticEaseInOut),
        typeof(QuinticEaseIn),
        typeof(QuinticEaseOut),
        typeof(QuinticEaseInOut),
        typeof(ExponentialEaseIn),
        typeof(ExponentialEaseOut),
        typeof(ExponentialEaseInOut),
        typeof(CircularEaseIn),
        typeof(CircularEaseOut),
        typeof(CircularEaseInOut),
        typeof(BackEaseIn),
        typeof(BackEaseOut),
        typeof(BackEaseInOut),
        typeof(ElasticEaseIn),
        typeof(ElasticEaseOut),
        typeof(ElasticEaseInOut),
        typeof(BounceEaseIn),
        typeof(BounceEaseOut),
        typeof(BounceEaseInOut),
    ];

    // Built at each Accept so easings registered by extensions loaded later are offered too.
    public static EasingItem[] CreateEditorItems(Type baseType, LibraryService library)
    {
        EasingItem[] typeItems = CreateEditorItems(
            baseType,
            library.GetTypesFromFormat(KnownLibraryItemFormats.Easing),
            type => FindTypeBasedItem(type, library),
            type => type.GetConstructor(Type.EmptyTypes) != null);
        var configuredItems = new List<EasingItem>();
        foreach (LibraryItem item in library.GetItemsFromFormat(KnownLibraryItemFormats.Easing))
        {
            if (item is SingleTypeLibraryItem { IsConfigured: true } configured
                && configured.ImplementationType.IsAssignableTo(baseType)
                && !configured.ImplementationType.IsAbstract
                && !configured.ImplementationType.ContainsGenericParameters
                && TryCreateItem(configured.ImplementationType, configured) is { } configuredItem)
            {
                configuredItems.Add(configuredItem);
            }
        }

        return [.. typeItems, .. configuredItems];
    }

    internal static EasingItem[] CreateEditorItems(Type baseType, IEnumerable<Type> registeredTypes, Func<Type, LibraryItem?> findItem)
        => CreateEditorItems(baseType, registeredTypes, findItem, null);

    private static EasingItem[] CreateEditorItems(
        Type baseType,
        IEnumerable<Type> registeredTypes,
        Func<Type, LibraryItem?> findItem,
        Func<Type, bool>? canCreate)
    {
        return GetTypes(baseType, s_builtInTypes, registeredTypes, canCreate)
            .Select(type => TryCreateItem(type, findItem(type)))
            .OfType<EasingItem>()
            .ToArray();
    }

    // The same easings as items of the library, with a curve to show each by. The built-in ones are not registered there.
    public static IEnumerable<(LibraryItem Item, Type Type, Easing Preview)> CreateLibraryItems(LibraryService library)
    {
        LibraryItem[] configured =
        [
            .. library.GetItemsFromFormat(KnownLibraryItemFormats.Easing)
                .Where(item => item is SingleTypeLibraryItem { IsConfigured: true }),
        ];
        foreach (Type type in GetTypes(
                     typeof(Easing), s_builtInTypes, library.GetTypesFromFormat(KnownLibraryItemFormats.Easing), null))
        {
            LibraryItem? registered = FindTypeBasedItem(type, library);
            if (TryCreateItem(type, registered) is { } item)
            {
                yield return (
                    registered ?? new SingleTypeLibraryItem(
                        KnownLibraryItemFormats.Easing, type, item.DisplayName, item.Description),
                    type, item.Preview);
            }
        }

        foreach (LibraryItem item in configured)
        {
            Type type = ((SingleTypeLibraryItem)item).ImplementationType;
            if (type.IsAssignableTo(typeof(Easing)) && TryCreateItem(type, item) is { } created)
                yield return (item, type, created.Preview);
        }
    }

    // A name registered through the library API wins, and that of a preset with the same values, as in the list.
    public static string GetName(Easing easing, LibraryService library)
    {
        Type type = EasingFamilies.IsLinear(easing) ? typeof(LinearEasing) : easing.GetType();
        // The items are made only for a type with presets, as a drag asks for the name with each of its steps.
        bool hasPresets = library.GetItemsFromFormat(KnownLibraryItemFormats.Easing)
            .Any(item => item is SingleTypeLibraryItem { IsConfigured: true } preset && preset.ImplementationType == type);
        return (hasPresets ? EasingItem.Find(CreateEditorItems(type, library), easing)?.DisplayName : null)
            ?? FindTypeBasedItem(type, library)?.DisplayName
            ?? TypeDisplayHelpers.GetLocalizedName(type);
    }

    // The item that offers a type as its constructor makes it.
    internal static LibraryItem? FindTypeBasedItem(Type type, LibraryService library)
        => library.GetItemsFromFormat(KnownLibraryItemFormats.Easing)
            .FirstOrDefault(item => item switch
            {
                SingleTypeLibraryItem single => !single.IsConfigured && single.ImplementationType == type,
                MultipleTypeLibraryItem multiple => multiple.Types.Values.Contains(type),
                _ => false,
            });

    private static IEnumerable<Type> GetTypes(
        Type baseType,
        Type[] builtInTypes,
        IEnumerable<Type> registeredTypes,
        Func<Type, bool>? canCreate)
    {
        return builtInTypes.Concat(registeredTypes.OrderBy(type => type.FullName, StringComparer.Ordinal))
            .Distinct()
            .Where(type => type.IsAssignableTo(baseType)
                           && !type.IsAbstract
                           && !type.ContainsGenericParameters
                           && (canCreate?.Invoke(type) ?? type.GetConstructor(Type.EmptyTypes) != null));
    }

    public static EasingItem? TryCreateItem(Type type, LibraryItem? libraryItem)
    {
        try
        {
            Func<Easing>? createInstance = libraryItem is SingleTypeLibraryItem { IsConfigured: true } configured
                                           && configured.ImplementationType == type
                ? () => (Easing)configured.CreateInstance()
                : null;
            // A name registered through the library API wins, as in the library picker.
            return new EasingItem(
                libraryItem?.DisplayName ?? TypeDisplayHelpers.GetLocalizedName(type),
                libraryItem?.Description ?? TypeDisplayHelpers.GetLocalizedDescription(type),
                type,
                // Matches the spline icon of the library tab; a default spline would look linear.
                type == typeof(SplineEasing) && createInstance == null
                    ? new SplineEasing(0.75f, 0.1f, 0.25f, 0.9f)
                    : null,
                createInstance);
        }
        catch (Exception ex)
        {
            // A failed extension constructor must not prevent the remaining previews from being shown.
            s_logger.LogWarning(ex, "Could not create a preview of the easing {EasingType}.", type);
            return null;
        }
    }
}
