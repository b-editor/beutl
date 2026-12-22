using Avalonia.Media;

namespace Beutl.Controls;

public sealed class PlayerMarkerEntry
{
    /// <summary>Creates a marker that the seek bar marks at <paramref name="time"/> and the list shows at <paramref name="timeText"/>.</summary>
    public PlayerMarkerEntry(string name, string timeText, MediaTime time, Color color)
    {
        Name = name;
        TimeText = timeText;
        Time = time;
        Color = color;
    }

    public string Name { get; }

    public string TimeText { get; }

    /// <summary>Gets where the marker lies.</summary>
    public MediaTime Time { get; }

    /// <summary>Gets the color of the marker's mark on the seek bar.</summary>
    public Color Color { get; }
}
