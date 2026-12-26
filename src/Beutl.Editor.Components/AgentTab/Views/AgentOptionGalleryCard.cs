using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Beutl.Agents;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.Views;

// The optionGallery node: visual candidates in one or two columns, each with a preview that opens the lightbox and an
// Apply button that runs the option's action. The option applied last is marked as chosen and the others as not chosen.
// Previews are decoded off the UI thread while the card is in the visual tree and released when it leaves.
internal sealed class AgentOptionGalleryCard : Border
{
    internal const string ChosenClass = "chosen";
    internal const string NotChosenClass = "not-chosen";
    private const int PreviewDecodeWidth = 640;
    private const int PreviewDecodeHeight = 480;

    private readonly AgentUiOptionGalleryNode _node;
    private readonly AgentUiSurfaceServices _services;
    private readonly AgentUiColumnsPanel _grid = new()
    {
        MinColumnWidth = 220,
        MaxColumns = 2,
        Spacing = AgentCardChrome.GridGutter,
    };
    private readonly Tile[] _tiles;
    private CancellationTokenSource? _loading;
    private bool _applying;

    public AgentOptionGalleryCard(AgentUiOptionGalleryNode node, AgentUiSurfaceServices services)
    {
        _node = node;
        _services = services;
        _tiles = node.Options.Select(CreateTile).ToArray();
        foreach (Tile tile in _tiles)
            _grid.Children.Add(tile.Root);
        Child = _grid;
        UpdateChoice();
    }

    internal int ColumnCount => _grid.Columns;
    internal IReadOnlyList<Border> TileViews => _tiles.Select(tile => tile.Root).ToArray();
    internal IReadOnlyList<bool> PlaceholderStates => _tiles.Select(tile => tile.ShowsPlaceholder).ToArray();
    internal Task PreviewsLoaded { get; private set; } = Task.CompletedTask;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _services.Choices.Changed += UpdateChoice;
        UpdateChoice();
        _loading = new CancellationTokenSource();
        PreviewsLoaded = LoadPreviewsAsync(_loading.Token);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _services.Choices.Changed -= UpdateChoice;
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
        foreach (Tile tile in _tiles)
            tile.SetPreview(null, null, failed: false);
    }

    private async Task LoadPreviewsAsync(CancellationToken ct)
    {
        string[] images = _node.Options.Select(option => option.Image).ToArray();
        await AgentUiImageSource.LoadAsync(
            images,
            _services.ProjectDirectory,
            PreviewDecodeWidth,
            PreviewDecodeHeight,
            ct,
            loaded =>
            {
                for (int i = 0; i < loaded.Length; i++)
                    _tiles[i].SetPreview(loaded[i].Path, loaded[i].Bitmap, failed: loaded[i].Bitmap is null);
            }
        );
    }

    private void UpdateChoice()
    {
        string? chosen = _services.Choices.GetChosenOptionId(_node);
        foreach (Tile tile in _tiles)
            tile.SetChosen(chosen is null ? null : tile.Option.Id == chosen, _applying);
    }

    private async void OnApply(Tile tile)
    {
        if (_applying)
            return;
        _applying = true;
        UpdateChoice();
        try
        {
            await _services.ApplyOptionAsync(tile.Option);
        }
        finally
        {
            _applying = false;
            UpdateChoice();
        }
    }

    private Tile CreateTile(AgentUiOption option)
    {
        var tile = new Tile(option);
        tile.ApplyButton.Click += (_, _) => OnApply(tile);
        tile.PreviewButton.Click += async (_, _) =>
        {
            if (tile.PreviewPath is { } path)
                await AgentUiImageSource.OpenLightboxAsync(tile.PreviewButton, option.Title, path);
        };
        return tile;
    }

    private sealed class Tile
    {
        private readonly Image _image = new() { Stretch = Stretch.Uniform };
        private readonly Control _placeholder = AgentUiImageSource.CreatePlaceholder();
        private readonly Border _chosenBadge;
        private readonly Border _previewBox;
        private readonly Border? _badge;
        private readonly FluentIcon _applyIcon = new()
        {
            Icon = Icon.Send,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly TextBlock _applyText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        private Bitmap? _bitmap;

        public Tile(AgentUiOption option)
        {
            Option = option;
            _placeholder.IsVisible = false;

            // The chosen option's preview carries an accent frame; the tile itself has none.
            _previewBox = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                ClipToBounds = true,
                Child = new Panel { Children = { _image, _placeholder } },
            };
            _previewBox.Bind(
                Border.BackgroundProperty,
                _previewBox.GetResourceObservable("ControlAltFillColorTertiaryBrush")
            );

            PreviewButton = new Button
            {
                Name = "OptionPreviewButton",
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new AgentUiAspectDecorator { MaxHeight = 200, Child = _previewBox },
            };
            AgentCardChrome.UseQuietActionTheme(PreviewButton);
            AutomationProperties.SetName(PreviewButton, option.Title);
            ToolTip.SetTip(PreviewButton, option.Title);

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
            header.Children.Add(
                new TextBlock
                {
                    Text = option.Title,
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                }
            );

            _chosenBadge = CreateBadge(
                AgentStrings.SurfaceOptionChosen,
                Icon.CheckmarkCircle,
                "AccentFillColorDefaultBrush",
                "TextOnAccentFillColorPrimaryBrush"
            );
            _chosenBadge.Name = "OptionChosenBadge";
            _chosenBadge.IsVisible = false;
            var badges = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Top,
            };
            if (!string.IsNullOrWhiteSpace(option.Badge))
            {
                _badge = CreateBadge(option.Badge, null, "SubtleFillColorSecondaryBrush", null);
                _badge.Name = "OptionBadge";
                ToolTip.SetTip(_badge, option.Badge);
                badges.Children.Add(_badge);
            }
            badges.Children.Add(_chosenBadge);
            Grid.SetColumn(badges, 1);
            header.Children.Add(badges);

            var content = new StackPanel { Spacing = AgentCardChrome.SectionSpacing };
            content.Children.Add(PreviewButton);
            content.Children.Add(header);
            if (!string.IsNullOrWhiteSpace(option.Detail))
                content.Children.Add(AgentCardChrome.Line(option.Detail, className: "agent-caption"));

            ApplyButton = new Button
            {
                Name = "OptionApplyButton",
                Padding = new Thickness(10, 4),
                MinHeight = 28,
                HorizontalAlignment = HorizontalAlignment.Left,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children = { _applyIcon, _applyText },
                },
            };
            content.Children.Add(ApplyButton);

            Root = new Border { Child = content };
            AutomationProperties.SetName(Root, option.Title);
        }

        public AgentUiOption Option { get; }
        public Border Root { get; }
        public Button PreviewButton { get; }
        public Button ApplyButton { get; }
        public string? PreviewPath { get; private set; }

        public bool ShowsPlaceholder => _placeholder.IsVisible;

        // failed shows the neutral placeholder; while a preview loads the box stays empty.
        public void SetPreview(string? path, Bitmap? bitmap, bool failed)
        {
            _image.Source = bitmap;
            _bitmap?.Dispose();
            _bitmap = bitmap;
            PreviewPath = bitmap is null ? null : path;
            _placeholder.IsVisible = failed;
        }

        // chosen is null while nothing has been applied yet.
        public void SetChosen(bool? chosen, bool applying)
        {
            Root.Classes.Set(ChosenClass, chosen == true);
            Root.Classes.Set(NotChosenClass, chosen == false);
            Root.Opacity = chosen == false ? 0.72 : 1;
            _chosenBadge.IsVisible = chosen == true;
            if (chosen == true)
                _previewBox.Bind(
                    Border.BorderBrushProperty,
                    _previewBox.GetResourceObservable("AccentFillColorDefaultBrush")
                );
            else
                _previewBox.BorderBrush = Brushes.Transparent;

            _applyText.Text = chosen == true ? AgentStrings.SurfaceOptionApplied : AgentStrings.SurfaceOptionApply;
            _applyIcon.Icon =
                chosen == true ? Icon.Checkmark
                : Option.Action is AgentUiNavigateAction ? Icon.ArrowForward
                : Icon.Send;
            ApplyButton.Classes.Set("accent", chosen != true);
            ApplyButton.IsEnabled = chosen != true && !applying;
            AutomationProperties.SetName(ApplyButton, _applyText.Text);
        }

        private static Border CreateBadge(string text, Icon? icon, string backgroundKey, string? foregroundKey)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            if (icon is { } value)
                panel.Children.Add(
                    new FluentIcon
                    {
                        Icon = value,
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center,
                    }
                );
            // A badge may be up to 64 characters; keep it to a short pill so it never pushes the title off a narrow tile.
            panel.Children.Add(
                new TextBlock
                {
                    Text = text,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 96,
                }
            );

            var badge = new Border
            {
                Padding = new Thickness(6, 1, 6, 2),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Top,
                Child = panel,
            };
            badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable(backgroundKey));
            if (foregroundKey is not null)
                badge.Bind(TextElement.ForegroundProperty, badge.GetResourceObservable(foregroundKey));
            return badge;
        }
    }
}
