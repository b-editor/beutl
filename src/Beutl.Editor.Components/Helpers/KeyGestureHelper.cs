using Avalonia;
using Avalonia.Input;

namespace Beutl.Editor.Components.Helpers;

public static class KeyGestureHelper
{
    public static KeyModifiers GetCommandModifier()
    {
        if (Application.Current is { PlatformSettings.HotkeyConfiguration: { } configuration })
        {
            return configuration.CommandModifiers;
        }
        else
        {
            return OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        }
    }

    // Ctrl, Shift, Alt or the Windows (Command) key, on either side.
    internal static bool IsModifierKey(Key key) =>
        key
            is Key.LeftAlt
                or Key.RightAlt
                or Key.LeftShift
                or Key.RightShift
                or Key.LeftCtrl
                or Key.RightCtrl
                or Key.LWin
                or Key.RWin;
}
