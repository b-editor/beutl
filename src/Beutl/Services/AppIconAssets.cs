using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Beutl.Services;

// The dark and the light app icons, as the resources that Beutl's windows (Views/AppIconStyles.axaml), title bars and
// Information page look up. Each is loaded once, on the UI thread.
internal static class AppIconAssets
{
    // A WindowIcon, for Window.Icon.
    public const string WindowIconKey = "AppWindowIcon";

    // A Bitmap of the rounded tile, for an Image.
    public const string ImageKey = "AppIconImage";

    // The light macOS tile, with the system's padding and shadow, which the Dock does not add to an image set as the
    // application's icon. It is linked from assets/logos.
    public static Uri MacOSLightTile { get; } = new("avares://Beutl/Assets/rounded-logo-light.png");

    // The 256 px light tile, which the Linux launchers also show.
    public static Uri LightTile { get; } = new("avares://Beutl.Controls/Assets/logo-light.png");

    private static Bitmap? s_darkImage;
    private static Bitmap? s_lightImage;
    private static WindowIcon? s_darkWindowIcon;
    private static WindowIcon? s_lightWindowIcon;

    public static Bitmap GetImage(AppIconVariant icon) =>
        icon == AppIconVariant.Light
            ? s_lightImage ??= Load(LightTile)
            : s_darkImage ??= Load(new Uri("avares://Beutl.Controls/Assets/logo.png"));

    public static WindowIcon GetWindowIcon(AppIconVariant icon) =>
        icon == AppIconVariant.Light
            ? s_lightWindowIcon ??= new WindowIcon(GetImage(icon))
            : s_darkWindowIcon ??= new WindowIcon(GetImage(icon));

    // Puts the icon where the windows and the images look it up. An icon already there is left alone, so nothing
    // re-renders for it.
    public static void Apply(IResourceDictionary resources, AppIconVariant icon)
    {
        Set(resources, WindowIconKey, GetWindowIcon(icon));
        Set(resources, ImageKey, GetImage(icon));
    }

    private static void Set(IResourceDictionary resources, string key, object value)
    {
        if (!resources.TryGetValue(key, out object? current) || !ReferenceEquals(current, value))
            resources[key] = value;
    }

    // The asset's bytes, for an integration that hands the icon to the OS.
    public static byte[] ReadAllBytes(Uri asset)
    {
        using Stream stream = AssetLoader.Open(asset);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static Bitmap Load(Uri asset)
    {
        using Stream stream = AssetLoader.Open(asset);
        return new Bitmap(stream);
    }
}
