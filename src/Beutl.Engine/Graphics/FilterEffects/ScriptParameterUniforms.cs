namespace Beutl.Graphics.Effects;

// The parameters of a shader script, which declares a value for each by its name.
internal static class ScriptParameterUniforms
{
    // The first parameter called name that has count numbers, or null. A yes or no is 1 or 0. A color is in the linear light that
    // the shader works in and not premultiplied, as SkSL gives it for layout(color); without its alpha it has three numbers.
    public static float[]? Find(IReadOnlyList<ScriptParameter.Resource> parameters, string name, int count)
    {
        foreach (ScriptParameter.Resource parameter in parameters)
        {
            if (parameter.Name == name && Convert(parameter, count) is { } values) return values;
        }

        return null;
    }

    private static float[]? Convert(ScriptParameter.Resource parameter, int count)
    {
        switch (parameter)
        {
            case NumberScriptParameter.Resource number when count == 1:
                return [number.Value];
            case BooleanScriptParameter.Resource flag when count == 1:
                return [flag.Value ? 1 : 0];
            case PointScriptParameter.Resource point when count == 2:
                return [point.Value.X, point.Value.Y];
            case ColorScriptParameter.Resource color when count is 3 or 4:
                var linear = color.Value.ToLinear();
                return count == 3 ? [linear.X, linear.Y, linear.Z] : [linear.X, linear.Y, linear.Z, linear.W];
            default:
                return null;
        }
    }
}
