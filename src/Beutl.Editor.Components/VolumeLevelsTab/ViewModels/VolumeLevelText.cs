using Beutl.Editor.Services;

namespace Beutl.Editor.Components.VolumeLevelsTab.ViewModels;

internal static class VolumeLevelText
{
    public static string Loudness(double? lufs) => lufs is { } value ? value.ToString("0.0", CultureInfo.CurrentCulture) : "—";

    // In dB, which the place says where there is more than one.
    public static string Change(double gain) => gain.ToString("+0.0;-0.0;0.0", CultureInfo.CurrentCulture);

    public static string Describe(VolumeResult result)
    {
        string done = result.Limited > 0
            ? string.Format(CultureInfo.CurrentCulture, Strings.LevelVolume_DoneWithLimiter, result.Limited)
            : Strings.LevelVolume_Done;
        return result.Skipped > 0 ? string.Format(CultureInfo.CurrentCulture, Strings.LevelVolume_Skipped, done, result.Skipped) : done;
    }
}
