using Avalonia.Data.Converters;

namespace Beutl.Editor.Components.VolumeLevelsTab.ViewModels;

internal static class VolumeLevelsConverters
{
    public static FuncValueConverter<int, bool> IsValue { get; } = new(basis => basis == (int)VolumeBasis.Value);
}
