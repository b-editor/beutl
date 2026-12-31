using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.IO;
using Beutl.Language;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// What an element has of one kind of settings. The properties are those of its objects.
internal sealed record ElementSettingPart(SettingKind Kind, IReadOnlyList<(EngineObject Object, IProperty Property)> Settings);

// Gives elements some of the settings of another one, by what the settings are about. What an element shows, and when, stays.
internal static class ElementSettings
{
    // What source has that at least one of targets can take.
    public static IReadOnlyList<ElementSettingPart> GetParts(Element source, IReadOnlyCollection<Element> targets)
    {
        var parts = new SortedDictionary<SettingKind, List<(EngineObject, IProperty)>>();
        foreach (Element target in targets)
        {
            foreach (Setting setting in Match(source, target))
            {
                if (!parts.TryGetValue(setting.Kind, out List<(EngineObject, IProperty)>? settings))
                    parts[setting.Kind] = settings = [];
                if (!settings.Contains((setting.From, setting.Source))) settings.Add((setting.From, setting.Source));
            }
        }

        return [.. parts.Where(part => part.Key != SettingKind.Effects || part.Value.Any(setting => HasEffects(setting.Item2)))
            .Select(part => new ElementSettingPart(part.Key, part.Value))];
    }

    // The caller makes what this changes a step of the history.
    public static void Paste(Element source, IEnumerable<Element> targets, IReadOnlyCollection<SettingKind> kinds)
    {
        foreach (Element target in targets)
        {
            foreach (Setting setting in Match(source, target).Where(setting => kinds.Contains(setting.Kind)).ToArray())
            {
                if (setting.Kind == SettingKind.Effects)
                    PasteEffects(setting.Source, setting.Target);
                else
                    Copy(setting.Source, setting.Target);
            }
        }
    }

    // What property of owner is about. What a property holds tells only where neither it nor its group in the panel does.
    public static SettingKind GetKind(EngineObject owner, IProperty property)
    {
        Attribute[] attributes = property.GetAttributes() ?? [];
        if (attributes.OfType<SettingKindAttribute>().FirstOrDefault() is { } own) return own.Kind;

        switch (attributes.OfType<DisplayAttribute>().FirstOrDefault()?.GroupName)
        {
            case nameof(GraphicsStrings.Transform):
                return SettingKind.Placement;
            case nameof(GraphicsStrings.Fill) or nameof(GraphicsStrings.Stroke) or nameof(GraphicsStrings.Appearance):
                return SettingKind.Appearance;
            case nameof(GraphicsStrings.FilterEffect) or nameof(AudioStrings.AudioEffect):
                return SettingKind.Effects;
        }

        return HoldsContent(property) ? SettingKind.Content : owner.GetType().GetCustomAttribute<SettingKindAttribute>()?.Kind ?? SettingKind.Own;
    }

    // A file, another object of a scene, the objects in a group, and what a person or a program wrote.
    private static bool HoldsContent(IProperty property)
        => property is IExpressionProperty { IsReference: true }
           || (property is IListProperty list && list.ElementType.IsAssignableTo(typeof(EngineObject)))
           || property.ValueType.IsAssignableTo(typeof(IFileSource))
           || property.ValueType.IsAssignableTo(typeof(Drawable))
           || property.ValueType.IsAssignableTo(typeof(Sound))
           || IsWritten(property);

    private static bool IsWritten(IProperty property)
        => property.GetAttributes()?.OfType<DataTypeAttribute>().Any(attribute =>
            attribute.DataType == DataType.MultilineText || attribute.CustomDataType == CustomDataTypes.Code) == true;

    private readonly record struct Setting(SettingKind Kind, EngineObject From, IProperty Source, IProperty Target);

    private static IEnumerable<Setting> Match(Element source, Element target)
    {
        foreach ((EngineObject from, EngineObject to) in Pair(source.Objects, target.Objects))
        {
            IReadOnlyList<IProperty> properties = to.GetDisplayProperties();
            foreach (IProperty property in from.GetDisplayProperties())
            {
                SettingKind kind = GetKind(from, property);
                if (kind != SettingKind.Content
                    && properties.FirstOrDefault(p => p.Name == property.Name && p.ValueType == property.ValueType) is { } match
                    && GetKind(to, match) == kind)
                {
                    yield return new Setting(kind, from, property, match);
                }
            }
        }
    }

    // The first of a type with the first of that type, and what is left then with what is left of the same kind.
    private static List<(EngineObject From, EngineObject To)> Pair(IEnumerable<EngineObject> source, IEnumerable<EngineObject> target)
    {
        var pairs = new List<(EngineObject, EngineObject)>();
        List<EngineObject> from = [.. source], to = [.. target];
        foreach (Func<EngineObject, EngineObject, bool> match in (ReadOnlySpan<Func<EngineObject, EngineObject, bool>>)
                 [static (a, b) => a.GetType() == b.GetType(), EngineObjectKinds.Same])
        {
            foreach (EngineObject obj in from.ToArray())
            {
                if (to.Find(candidate => match(obj, candidate)) is not { } found) continue;

                pairs.Add((obj, found));
                from.Remove(obj);
                to.Remove(found);
            }
        }

        return pairs;
    }

    // With the keyframes, at their times, and the expression.
    internal static void Copy(IProperty from, IProperty to)
    {
        if (from is IListProperty items && to is IListProperty list)
        {
            list.Clear();
            foreach (object? item in items)
                list.Add(ObjectRegeneration.CopyOwnedValue(item));
            return;
        }

        object? value = ObjectRegeneration.CopyOwnedValue(from.Value);
        if (value is CoreObject || !Equals(value, to.Value)) to.Value = value;
        if (from is not IExpressionProperty source || to is not IExpressionProperty target) return;

        if (source.Expression is null && target.Expression is null) return;

        ((IExpressionChainHost)target).SetExpressionChain(
            (IExpression?)ObjectRegeneration.CopyOwnedValue(ExpressionChain.FindKeyFrames(source.Expression)));
        if (source.HasExpression && source.SerializeExpression() is { } expression) target.DeserializeExpression(expression);
    }

    private static bool IsPlain(IProperty property) => property is not IExpressionProperty { Expression: not null };

    private static bool HasEffects(IProperty property) => !IsPlain(property) || ReadEffects(property.Value).Count > 0;

    private static IReadOnlyList<CoreObject> ReadEffects(object? value)
        => GetItems(value) is { } items ? [.. items.OfType<CoreObject>()] : value is CoreObject single ? [single] : [];

    private static IListProperty? GetItems(object? group) => group switch
    {
        FilterEffectGroup effects => effects.Children,
        AudioEffectGroup effects => effects.Children,
        _ => null,
    };

    // An effect takes the place of the one of its kind, and the others stay, so that pasting again after a change does not pile
    // them up.
    private static void PasteEffects(IProperty from, IProperty to)
    {
        IReadOnlyList<CoreObject> pasted = ReadEffects(from.Value);
        if (!IsPlain(from) || !IsPlain(to))
        {
            Copy(from, to);
            return;
        }

        if (pasted.Count == 0) return;

        List<CoreObject> left = [.. ReadEffects(to.Value)];
        // One effect alone is the value, as the editors keep it, until there is a second one.
        if (GetItems(to.Value) is null && (pasted.Count > 1 || (left.Count > 0 && !AreSame(pasted[0], left[0]))))
        {
            to.Value = pasted[0] is AudioEffect ? new AudioEffectGroup() : new FilterEffectGroup();
            foreach (CoreObject effect in left)
                GetItems(to.Value)!.Add(effect);
        }

        bool isGroupOff = GetItems(from.Value) is not null && from.Value is EngineObject { IsEnabled.Value: false };
        foreach (CoreObject effect in pasted)
        {
            CoreObject? same = left.Find(own => AreSame(effect, own));
            var copy = (CoreObject)ObjectRegeneration.CopyOwnedValue(effect)!;
            KeepContent(copy, same);
            // Off with the group they are in, which does not go along.
            if (isGroupOff) ((EngineObject)copy).IsEnabled.Value = false;
            if (same is not null) left.Remove(same);

            if (GetItems(to.Value) is not { } items)
                to.Value = copy;
            else if (same is not null)
                items[items.IndexOf(same)] = copy;
            else
                items.Add(copy);
        }
    }

    // Two scripts are the same effect only while they say the same.
    private static bool AreSame(CoreObject a, CoreObject b)
        => a.GetType() == b.GetType() && a.Properties.Where(IsWritten).Select(property => property.Value)
            .SequenceEqual(b.Properties.Where(IsWritten).Select(property => property.Value));

    // What belongs to the media an effect is used on, such as the subjects picked in a video, is not that of other media.
    private static void KeepContent(CoreObject effect, CoreObject? replaced)
    {
        foreach (IProperty property in effect.Properties)
        {
            IProperty? own = replaced?.Properties.First(p => p.Name == property.Name);
            if (property.GetAttributes()?.OfType<SettingKindAttribute>().FirstOrDefault()?.Kind == SettingKind.Content)
            {
                property.Value = own?.Value ?? property.DefaultValue;
                continue;
            }

            List<CoreObject> left = [.. ReadHeldEffects(own)];
            foreach (CoreObject held in ReadHeldEffects(property))
            {
                CoreObject? same = left.Find(candidate => AreSame(held, candidate));
                KeepContent(held, same);
                if (same is not null) left.Remove(same);
            }
        }
    }

    // The effects in an effect, such as those of a group in a group.
    private static IEnumerable<CoreObject> ReadHeldEffects(IProperty? property) => property switch
    {
        null or IExpressionProperty { IsReference: true } => [],
        IListProperty items => items.OfType<CoreObject>().Where(item => item is FilterEffect or AudioEffect),
        _ => property.Value is FilterEffect or AudioEffect ? [(CoreObject)property.Value] : [],
    };
}
