using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Beutl.Editor.Components.ArrangedProperties.ViewModels;
using AImage = Avalonia.Controls.Image;

namespace Beutl.Editor.Components.ArrangedProperties.Views;

// The balls of the looks beside each other.
internal sealed class MaterialLooksRow : UserControl
{
    private static readonly Dictionary<string, Bitmap> s_pictures = [];

    private readonly List<ToggleButton> _tiles = [];
    private readonly CompositeDisposable _subscriptions = [];

    public MaterialLooksRow()
    {
        var tiles = new UniformGrid { Rows = 1 };
        AutomationProperties.SetName(tiles, GraphicsStrings.MaterialLook);
        foreach (MaterialLook look in MaterialLooksViewModel.Looks)
        {
            var tile = new ToggleButton
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0, 6),
                [!ThemeProperty] = new DynamicResourceExtension("MaterialLookTile"),
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new AImage { Source = FindPicture(look.Picture), Width = 48, Height = 48 },
                        new TextBlock { Text = look.Name, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                },
            };
            AutomationProperties.SetName(tile, look.Name);
            ToolTip.SetTip(tile, look.Name);
            tile.Click += (_, _) =>
            {
                if (DataContext is not MaterialLooksViewModel viewModel) return;

                viewModel.Choose(look);
                // A click on the one that is taken would put it out.
                Show(viewModel.Selected.Value);
            };
            _tiles.Add(tile);
            tiles.Children.Add(tile);
        }

        Content = tiles;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _subscriptions.Clear();
        if (DataContext is not MaterialLooksViewModel viewModel) return;

        viewModel.Selected.Subscribe(Show).DisposeWith(_subscriptions);
        viewModel.CanEdit.Subscribe(canEdit => IsEnabled = canEdit).DisposeWith(_subscriptions);
    }

    private void Show(int selected)
    {
        for (int index = 0; index < _tiles.Count; index++) _tiles[index].IsChecked = index == selected;
    }

    private static Bitmap FindPicture(string name)
    {
        if (!s_pictures.TryGetValue(name, out Bitmap? picture))
        {
            using Stream stream = AssetLoader.Open(new Uri($"avares://Beutl.Editor.Components/Assets/MaterialLooks/{name}.png"));
            s_pictures[name] = picture = new Bitmap(stream);
        }

        return picture;
    }
}
