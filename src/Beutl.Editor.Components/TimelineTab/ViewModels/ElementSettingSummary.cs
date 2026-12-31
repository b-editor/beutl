using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Beutl.Animation;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Media;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// The name of a part of an element's settings, and in a few words what is in it.
internal static class ElementSettingSummary
{
    private const int MaxValues = 2;

    public static string GetName(ElementSettingPart part) => part.Kind switch
    {
        SettingKind.Text => Strings.PasteSettings_Text,
        SettingKind.Volume => AudioStrings.Sound_Gain,
        SettingKind.Placement => GraphicsStrings.Placement,
        SettingKind.Appearance => GraphicsStrings.Appearance,
        SettingKind.Effects => GraphicsStrings.Effects,
        SettingKind.Speed => GraphicsStrings.Speed,
        // Only objects of its type have them.
        _ => TypeDisplayHelpers.GetLocalizedName(part.Settings[0].Object.GetType()),
    };

    // What was changed first in it, or its first value where nothing was.
    public static string Describe(ElementSettingPart part)
    {
        string name = GetName(part);
        IEnumerable<IProperty> properties = part.Settings.Select(setting => setting.Property);
        if (part.Kind == SettingKind.Effects)
        {
            return Join(properties.SelectMany(property => GetEffects(property.Value))
                .Select(effect => TypeDisplayHelpers.GetLocalizedName(effect.GetType())));
        }

        // A brush has no value to tell, only that there is one.
        string[] changed = [.. DescribeChanged(properties, name).OrderBy(text => text.IsObject).Select(text => text.Text).Take(MaxValues)];
        return changed.Length > 0
            ? Join(changed)
            : properties.Select(property => DescribeValue(property, name)).FirstOrDefault(text => text is not null) ?? string.Empty;
    }

    private static string Join(IEnumerable<string> texts)
        => string.Join(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "ja" or "zh" ? "、" : ", ", texts);

    private static IEnumerable<EngineObject> GetEffects(object? value) => value switch
    {
        FilterEffectGroup group => group.Children,
        Audio.Effects.AudioEffectGroup group => group.Children,
        EngineObject effect => [effect],
        _ => [],
    };

    private static IEnumerable<(string Text, bool IsObject)> DescribeChanged(IEnumerable<IProperty> properties, string partName)
    {
        foreach (IProperty property in properties)
        {
            if (property.Value is Transform transform)
            {
                foreach ((string Text, bool IsObject) text in DescribeTransform(transform)) yield return text;
            }
            else if (IsMoving(property) || (property.Value is not Collections.ICoreList and not null && !Equals(property.Value, property.DefaultValue)))
            {
                yield return (DescribeValue(property, partName) ?? Property.GetLocalizedName(property), property.Value is EngineObject);
            }
        }
    }

    private static IEnumerable<(string Text, bool IsObject)> DescribeTransform(Transform transform)
        => transform is TransformGroup group
            ? group.Children.Where(child => child.IsEnabled.Value).SelectMany(DescribeTransform)
            : DescribeChanged(transform.GetDisplayProperties(), string.Empty);

    // Keyframes or an expression, whose value is another one at another time.
    private static bool IsMoving(IProperty property) => property is IExpressionProperty { Expression: not null };

    // Null for what has no short text. A value of the part's own name is only the value.
    private static string? DescribeValue(IProperty property, string partName)
    {
        string name = Property.GetLocalizedName(property);
        if (IsMoving(property)) return name;

        string? value = property.Value switch
        {
            FontFamily font => font.Name,
            // One without a name in the language of the user is not told.
            Enum choice => choice.GetType().GetField(choice.ToString()) is { } field && field.GetCustomAttribute<DisplayAttribute>() is not null
                ? TypeDisplayHelpers.GetLocalizedName(field)
                : null,
            bool on => on ? name : null,
            var number => ObjectSummary.FormatNumber(number, PropertyEditorViewModel.FindUnitSymbol(property.GetAttributes())),
        };
        return value is null || value == name || name == partName || property.Value is FontFamily ? value : $"{name} {value}";
    }
}
