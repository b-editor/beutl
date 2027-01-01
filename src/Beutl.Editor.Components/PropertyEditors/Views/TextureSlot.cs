using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using AImageBrush = Avalonia.Media.ImageBrush;
using AStretch = Avalonia.Media.Stretch;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The small frame at the end of a field that holds the picture of a texture. A click chooses it.
internal sealed class TextureSlot : Button
{
    private const int PictureSize = 32;

    private readonly TextureSourceEditorViewModel _viewModel;
    private readonly Border _frame;
    private readonly FluentIcon _icon;
    private readonly CompositeDisposable _subscriptions = [];
    private Flyout? _settings;
    private string? _shownFile;
    private Bitmap? _picture;

    public TextureSlot(TextureSourceEditorViewModel viewModel)
    {
        _viewModel = viewModel;
        _icon = new FluentIcon { FontSize = 11, [!ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush") };
        _frame = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("ColorPickerButtonOutline"),
            Child = _icon,
        };
        Content = _frame;
        Padding = default;
        Classes.Add("size-24x24");
        HorizontalContentAlignment = HorizontalAlignment.Center;
        VerticalContentAlignment = VerticalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        this[!ThemeProperty] = new DynamicResourceExtension("TransparentButton");
        this[!IsEnabledProperty] = viewModel.CanEdit.ToBinding();
        AutomationProperties.SetName(this, viewModel.Header);
        ContextFlyout = CreateContextMenu();
    }

    protected override Type StyleKeyOverride => typeof(Button);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_viewModel.IsDisposed) return;

        _viewModel.ImageFile.CombineLatest(_viewModel.Value, _viewModel.ValueDifference, (file, _, difference) => difference is null ? file : null)
            .Subscribe(Show).DisposeWith(_subscriptions);
        _viewModel.ContentName
            .Subscribe(name => ToolTip.SetTip(this, name is null ? _viewModel.Header : $"{_viewModel.Header}{Environment.NewLine}{name}"))
            .DisposeWith(_subscriptions);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _subscriptions.Clear();
        _settings?.Hide();
        _shownFile = null;
        ShowPicture(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnClick()
    {
        base.OnClick();
        Open();
    }

    // The choices, with the one that is taken.
    public void Open()
    {
        if (_viewModel.IsDisposed) return;

        var menu = new FAMenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        Add(StatusStrings.None, _viewModel.Value.Value is null, _viewModel.ChangeToNull);
        Add(GraphicsStrings.TextureSource_ImageFile, _viewModel.IsImageTextureSource.Value, ChooseFile);
        Add(GraphicsStrings.DrawableTextureSource, _viewModel.IsDrawableTextureSource.Value, OpenDrawable);
        menu.ShowAt(this);

        void Add(string text, bool isTaken, Action choose)
        {
            var item = new FARadioMenuFlyoutItem { Text = text, IsChecked = isTaken };
            item.Click += (_, _) =>
            {
                if (!_viewModel.IsDisposed) choose();
            };
            menu.Items.Add(item);
        }
    }

    // What the picture itself can do, such as to follow an input of the scene, is in its settings.
    public FAMenuFlyout CreateContextMenu()
    {
        var settings = new FAMenuFlyoutItem { Text = Strings.Settings };
        settings.Click += (_, _) => OpenSettings();
        var reset = new FAMenuFlyoutItem { Text = Strings.Reset };
        reset.Click += (_, _) =>
        {
            if (!_viewModel.IsDisposed) _viewModel.Reset();
        };
        var menu = new FAMenuFlyout { Placement = PlacementMode.Pointer, Items = { settings, reset } };
        menu.Opening += (_, _) => settings.IsVisible = !_viewModel.IsDisposed && _viewModel.Value.Value is not null;
        return menu;
    }

    private async void ChooseFile()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;

        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(SharedFilePickerOptions.OpenImage());
        using IDisposable ownership = SharedFilePickerOptions.OwnStorageFiles(files);
        if (files is [var file] && file.TryGetLocalPath() is { } path && !_viewModel.IsDisposed) _viewModel.ChooseImage(path);
    }

    private void OpenDrawable()
    {
        if (!_viewModel.IsDrawableTextureSource.Value) _viewModel.ChangeToDrawableTextureSource();
        OpenSettings();
    }

    // In a window beside the field.
    private void OpenSettings()
    {
        if (_viewModel.IsDisposed) return;

        _viewModel.IsExpanded.Value = true;
        _settings = new Flyout
        {
            Content = new ScrollViewer
            {
                Width = 384,
                MaxHeight = 480,
                Content = new PropertiesEditor
                {
                    Padding = default,
                    [!DataContextProperty] = _viewModel.ChildContext.ToBinding(),
                    [!IsEnabledProperty] = _viewModel.CanEdit.ToBinding(),
                },
            },
        };
        _settings.Closed += (_, _) => _settings = null;
        SideWindow.Show(_settings, this);
    }

    private void Show(string? file)
    {
        _icon.Icon = _viewModel.IsDrawableTextureSource.Value ? Icon.Shapes : Icon.Image;
        if (_shownFile == file) return;

        _shownFile = file;
        ShowPicture(null);
        if (file is not null) _ = LoadAsync(file);
    }

    private async Task LoadAsync(string file)
    {
        Bitmap? picture = await Task.Run(() =>
        {
            try
            {
                using FileStream stream = File.OpenRead(file);
                return Bitmap.DecodeToWidth(stream, PictureSize);
            }
            catch (Exception)
            {
                // A file that is gone, or of a kind that only the engine reads, keeps the icon.
                return null;
            }
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_shownFile == file) ShowPicture(picture);
            else picture?.Dispose();
        });
    }

    private void ShowPicture(Bitmap? picture)
    {
        _frame.Background = picture is null ? null : new AImageBrush(picture) { Stretch = AStretch.UniformToFill };
        _icon.IsVisible = picture is null;
        _picture?.Dispose();
        _picture = picture;
    }
}
