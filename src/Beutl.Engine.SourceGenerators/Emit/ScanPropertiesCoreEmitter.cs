using System.Text;

using Beutl.Engine.SourceGenerators.Models;

namespace Beutl.Engine.SourceGenerators.Emit;

public static class ScanPropertiesCoreEmitter
{
    // Avoid colliding with the enclosing generic type's type parameters when generating ScanPropertiesCore<T>().
    private static string GenerateGenericTypeParameter(ClassInfo info)
    {
        int num = 1;
        string baseName = "T";
        string name = baseName;
        while (info.TypeParameterNames.Contains(name))
        {
            name = $"{baseName}{num}";
            num++;
        }
        return name;
    }

    public static void Emit(StringBuilder sb, string indent, ClassInfo info)
    {
        string genericTypeParam = GenerateGenericTypeParameter(info);
        string currentTypeDisplay = info.CurrentTypeDisplay;

        EmitFields(sb, indent, info);

        sb.Append(indent).AppendLine($"protected override global::System.Collections.Generic.IEnumerable<global::Beutl.IProperty> ScanPropertiesCore<{genericTypeParam}>()");
        sb.Append(indent).AppendLine("{");

        string innerIndent = indent + "    ";

        sb.Append(innerIndent).AppendLine($"if (typeof({genericTypeParam}) == typeof({currentTypeDisplay}))");
        sb.Append(innerIndent).AppendLine("{");

        string bodyIndent = innerIndent + "    ";

        foreach (ScannedPropertyInfo prop in info.OrderedProperties)
        {
            EmitPropertyScan(sb, bodyIndent, prop.Name, prop.EmittedAttributes);
        }

        sb.Append(innerIndent).AppendLine("}");
        sb.Append(innerIndent).AppendLine("else");
        sb.Append(innerIndent).AppendLine("{");
        sb.Append(bodyIndent).AppendLine($"foreach (global::Beutl.IProperty __prop in base.ScanPropertiesCore<{genericTypeParam}>())");
        sb.Append(bodyIndent).AppendLine("    yield return __prop;");
        sb.Append(innerIndent).AppendLine("}");

        sb.Append(indent).AppendLine("}");
    }

    private static void EmitFields(StringBuilder sb, string indent, ClassInfo info)
    {
        foreach (ValuePropertyInfo prop in info.ValueProperties)
        {
            EmitAttributeField(sb, indent, prop.Name);
            EmitValidatorField(sb, indent, prop.Name);
        }

        foreach (ObjectPropertyInfo prop in info.ObjectProperties)
        {
            EmitAttributeField(sb, indent, prop.Name);
            EmitValidatorField(sb, indent, prop.Name);
        }

        foreach (ListPropertyInfo prop in info.ListProperties)
        {
            EmitAttributeField(sb, indent, prop.Name);
            EmitValidatorField(sb, indent, prop.Name);
        }
    }

    // Filled by the first scan rather than by the type initializer, which may be the one making the object.
    private static void EmitAttributeField(StringBuilder sb, string indent, string propName)
    {
        sb.Append(indent).AppendLine($"private static global::System.Attribute[]? __attrs_{propName};");
        sb.AppendLine();
    }

    private static void EmitAttributeArray(StringBuilder sb, string indent, string propName, EquatableArray<string> emittedAttrs)
    {
        sb.Append(indent).Append($"__attrs_{propName} ??= [");
        if (emittedAttrs.Count > 0)
        {
            sb.AppendLine();
            foreach (string attrCode in emittedAttrs)
            {
                sb.Append(indent).AppendLine($"    {attrCode},");
            }
            sb.Append(indent);
        }

        sb.AppendLine("];");
    }

    private static void EmitValidatorField(StringBuilder sb, string indent, string propName)
    {
        sb.Append(indent).AppendLine($"private static global::Beutl.Validation.IValidator? __validator_{propName};");
        sb.AppendLine();
    }

    private static void EmitPropertyScan(StringBuilder sb, string indent, string propName, EquatableArray<string> emittedAttrs)
    {
        EmitAttributeArray(sb, indent, propName, emittedAttrs);
        sb.Append(indent).AppendLine($"__validator_{propName} ??= {propName}.CreateValidator(__attrs_{propName});");
        sb.Append(indent).AppendLine($"{propName}.SetValidator(__validator_{propName});");
        sb.Append(indent).AppendLine($"{propName}.SetAttributes(\"{propName}\", __attrs_{propName});");
        sb.Append(indent).AppendLine($"{propName}.SetOwnerObject(this);");
        sb.Append(indent).AppendLine($"yield return {propName};");
        sb.AppendLine();
    }
}
