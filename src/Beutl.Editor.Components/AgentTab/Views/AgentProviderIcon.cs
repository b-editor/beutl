using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.Views;

// Draws the provider's own full-color mark instead of a generic glyph. The light and dark assets differ for logos
// that are black on a light background, such as Copilot and Kimi.
internal sealed class AgentProviderIcon : UserControl
{
    private static readonly Dictionary<(AgentProviderBrand Brand, bool Dark), Bitmap?> s_images = [];
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly PathIcon _fallback = new() { Data = Geometry.Parse(AcpGeometry) };

    public static readonly StyledProperty<AgentProviderBrand> BrandProperty = AvaloniaProperty.Register<
        AgentProviderIcon,
        AgentProviderBrand
    >(nameof(Brand), AgentProviderBrand.Acp);

    public AgentProviderIcon()
    {
        Classes.Add("agent-provider-glyph");
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.HighQuality);
        Content = new Panel { Children = { _image, _fallback } };
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        ActualThemeVariantChanged += (_, _) => UpdateGlyph();
        UpdateGlyph();
    }

    public AgentProviderBrand Brand
    {
        get => GetValue(BrandProperty);
        set => SetValue(BrandProperty, value);
    }

    internal bool HasBrandImage => _image.IsVisible && _image.Source is not null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateGlyph();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BrandProperty)
            UpdateGlyph();
    }

    private void UpdateGlyph()
    {
        Bitmap? image = ResolveImage(Brand, ActualThemeVariant == ThemeVariant.Dark);
        _image.Source = image;
        _image.IsVisible = image is not null;
        _fallback.IsVisible = image is null;
    }

    private static Bitmap? ResolveImage(AgentProviderBrand brand, bool dark)
    {
        if (Slug(brand) is not { } slug)
            return null;

        (AgentProviderBrand Brand, bool Dark) key = (brand, dark);
        if (s_images.TryGetValue(key, out Bitmap? cached))
            return cached;

        Bitmap? bitmap = null;
        try
        {
            using Stream stream = AssetLoader.Open(
                new Uri($"avares://Beutl.Editor.Components/Assets/ProviderIcons/{slug}-{(dark ? "dark" : "light")}.png")
            );
            bitmap = new Bitmap(stream);
        }
        catch (Exception)
        {
            // A missing asset falls back to the generic mark instead of breaking the whole row.
        }

        s_images[key] = bitmap;
        return bitmap;
    }

    private static string? Slug(AgentProviderBrand brand) =>
        brand switch
        {
            AgentProviderBrand.ClaudeCode => "claude",
            AgentProviderBrand.Codex => "codex",
            AgentProviderBrand.Gemini => "gemini",
            AgentProviderBrand.Antigravity => "antigravity",
            AgentProviderBrand.GitHubCopilot => "copilot",
            AgentProviderBrand.Cursor => "cursor",
            AgentProviderBrand.OpenCode => "opencode",
            AgentProviderBrand.QwenCode => "qwen",
            AgentProviderBrand.Cline => "cline",
            AgentProviderBrand.Kimi => "kimi",
            AgentProviderBrand.MistralVibe => "mistral",
            _ => null,
        };

    private const string AcpGeometry =
        "F1 M7.5,2 C8,2 8.4,2.4 8.4,2.9 L8.4,7 L15.6,7 L15.6,2.9 C15.6,2.4 16,2 16.5,2 "
        + "C17,2 17.4,2.4 17.4,2.9 L17.4,7 L19,7 A1,1 0 0 1 19,9 L18,9 L18,12 A6,6 0 0 1 13,17.9 "
        + "L13,21 A1,1 0 0 1 11,21 L11,17.9 A6,6 0 0 1 6,12 L6,9 L5,9 A1,1 0 0 1 5,7 L6.6,7 "
        + "L6.6,2.9 C6.6,2.4 7,2 7.5,2 Z M8,9 L8,12 A4,4 0 0 0 16,12 L16,9 Z";
}
