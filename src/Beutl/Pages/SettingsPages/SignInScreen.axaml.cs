using Avalonia.Controls;
using Avalonia.Styling;

using Beutl.Controls.Styling;

namespace Beutl.Pages.SettingsPages;

public partial class SignInScreen : UserControl
{
    public SignInScreen()
    {
        InitializeComponent();
        OnActualThemeVariantChanged(null, EventArgs.Empty);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        bool isDark = HighContrast.HasDarkWindow(ActualThemeVariant);
        githubLightLogo.IsVisible = !isDark;
        githubDarkLogo.IsVisible = isDark;
    }
}
