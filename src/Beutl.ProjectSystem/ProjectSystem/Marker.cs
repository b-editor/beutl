using System.ComponentModel.DataAnnotations;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.ProjectSystem;

// What every marker holds: a time, a name, a color and a note. What the time counts from depends on where the marker
// is kept: a scene's markers count from the scene's start, an element's from the element's.
public abstract partial class Marker : Hierarchical
{
    protected Marker()
    {
        ScanProperties<Marker>();
    }

    [Display(Name = nameof(Strings.StartTime), ResourceType = typeof(Strings))]
    public IProperty<MediaTime> Time { get; } =
        new ValueOnlyProperty<MediaTime>(MediaTime.Zero)
        {
            Coerce = static (_, value) => value < MediaTime.Zero ? MediaTime.Zero : value,
        };

    public IProperty<Color> Color { get; } = Property.CreateValue(Colors.Yellow);

    public IProperty<string> Note { get; } =
        new ValueOnlyProperty<string>(string.Empty) { Coerce = static (_, value) => value ?? string.Empty };

    private protected void Initialize(MediaTime time, string? name, Color? color, string? note)
    {
        Time.Value = time;
        Name.Value = name ?? string.Empty;
        Color.Value = color ?? Colors.Yellow;
        Note.Value = note ?? string.Empty;
    }
}
