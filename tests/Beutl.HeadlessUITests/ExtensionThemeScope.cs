using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// The app of the tests while it shows a theme of an extension. ThemeService takes the theme before it away then, and with it the
// border theme that TestApp.axaml merges into Dark, so until this is disposed Dark is Dark (Classic), as in the app.
internal sealed class ExtensionThemeScope : IDisposable
{
    private readonly ThemeVariant _variant;
    private readonly ThemeVariantScope _requested;
    private readonly IThemeVariantProvider? _darkOfTheTests;

    public ExtensionThemeScope(ThemeVariant variant)
    {
        _variant = variant;
        Application.Current!.Resources.ThemeDictionaries.Remove(ThemeVariant.Dark, out _darkOfTheTests);
        _requested = ThemeVariantScope.Use(variant);
    }

    // Applies `theme` as ThemeService does, until the result is disposed.
    public IDisposable Apply(IResourceProvider theme)
    {
        IResourceProvider completed = ThemeColorTokens.Complete(theme, _variant);
        IList<IResourceProvider> merged = Application.Current!.Resources.MergedDictionaries;
        merged.Add(completed);
        return Disposable.Create(() => merged.Remove(completed));
    }

    public void Dispose()
    {
        _requested.Dispose();
        if (_darkOfTheTests is not null)
        {
            Application.Current!.Resources.ThemeDictionaries[ThemeVariant.Dark] = _darkOfTheTests;
        }
    }
}
