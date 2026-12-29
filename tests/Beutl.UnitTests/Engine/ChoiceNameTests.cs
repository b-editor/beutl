using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics3D.Gizmo;
using Beutl.Media;
using Beutl.Media.Decoding;

namespace Beutl.UnitTests.Engine;

// What one chooses in the property panel has a name of its own, which the language files translate, and not that of the code.
[TestFixture]
public sealed class ChoiceNameTests
{
    // These show without their names: as icons, in a menu or an editor of their own, or not at all.
    private static readonly Type[] s_shownOtherwise =
    [
        typeof(AlignmentX), typeof(AlignmentY), typeof(VideoTransferInterpretation),
        typeof(DeinterlaceMode), typeof(DeinterlaceFieldOrder), typeof(DeinterlaceMethod), typeof(DeinterlaceFrameRateMode),
        typeof(GizmoMode), typeof(GizmoSpace),
    ];

    // These are called the same in every language: the faces of a font, and the curves that have the names of people.
    private static readonly Type[] s_properNames = [typeof(FontWeight), typeof(ToneMappingOperator)];

    private static IEnumerable<Type> Choices()
        => typeof(EngineObject).Assembly.GetTypes()
            .Where(type => type.IsAssignableTo(typeof(EngineObject)))
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(property => property.PropertyType.IsAssignableTo(typeof(IProperty)) && property.PropertyType.IsGenericType)
            .Select(property => property.PropertyType.GetGenericArguments()[0])
            .Select(type => Nullable.GetUnderlyingType(type) ?? type)
            .Where(type => type.IsEnum)
            .Except([.. s_shownOtherwise, .. s_properNames])
            .Append(typeof(Beutl.Graphics.RelativeUnit))
            .OrderBy(type => type.Name);

    [TestCaseSource(nameof(Choices))]
    public void Every_value_has_a_name_from_the_language_files(Type type)
    {
        FieldInfo[] values = type.GetFields(BindingFlags.Public | BindingFlags.Static);
        // A number needs no translation.
        Assert.That(
            values.Where(value => value.GetCustomAttribute<DisplayAttribute>() is not { Name: { } name } display
                || (display.ResourceType is null && !int.TryParse(name, out _))).Select(value => value.Name),
            Is.Empty);
        Assert.That(values.Select(value => value.GetCustomAttribute<DisplayAttribute>()!.GetName()), Is.Unique.And.All.Not.Empty);
    }
}
