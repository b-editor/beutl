using System.Collections.Immutable;
using System.Globalization;
using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Language;
using FluentAvalonia.Core;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Controls.PropertyEditors;

// The palette tab of the color pickers: a button that makes a new palette, then the recent colors, the open
// project's palettes, the user's palettes and the default palette, each under its name. A click on a color raises ColorSelected. The palettes of the project
// and the user take the current color with their + button, and their menus name, order, move and delete them.
public sealed partial class ColorPaletteView : TemplatedControl
{
    private readonly List<ColorPaletteItem> _items = [];
    private (PaletteScope Scope, int Index, ColorPalette Palette)[] _listed = [];
    private ColorPaletteService? _subscribedService;
    private StackPanel? _sections;

    // Where the last menu or name box was opened, which holds the keyboard until it has made its change.
    private FocusPlace? _flyoutPlace;
    private bool _isFlyoutChange;
    private FocusPlace? _placeToRestore;

    public ColorPaletteView()
    {
        AddHandler(ColorPaletteItem.ClickEvent, OnItemClick);
        AddHandler(ContextRequestedEvent, OnContextRequested);
    }

    public event TypedEventHandler<ColorPaletteView, Color>? ColorSelected;

    // The color being edited: the colors equal to it are ringed, and + adds it.
    [GeneratedStyledProperty]
    public partial Color CurrentColor { get; set; }

    internal ColorPaletteService? Service
    {
        get => ColorPaletteService.GetService(this);
        set => ColorPaletteService.SetService(this, value);
    }

    // Rings the color the picker shows and hands a color picked here to pick, until the result is disposed.
    internal IDisposable Connect(SimpleColorPicker picker, Action<Color2> pick)
    {
        TypedEventHandler<ColorPaletteView, Color> onSelected = (_, color) => pick(color);
        ColorSelected += onSelected;
        IDisposable follow = picker
            .GetObservable(SimpleColorPicker.ColorProperty)
            .Subscribe(color => CurrentColor = color);

        return Disposable.Create(() =>
        {
            ColorSelected -= onSelected;
            follow.Dispose();
        });
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _sections = e.NameScope.Find<StackPanel>("PART_Sections");
        Rebuild();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe();
        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Unsubscribe();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CurrentColorProperty)
        {
            UpdateSelection();
        }
        else if (change.Property == ColorPaletteService.ServiceProperty)
        {
            if (VisualRoot != null)
                Subscribe();
            Rebuild();
        }
    }

    private void Subscribe()
    {
        Unsubscribe();
        _subscribedService = Service;
        if (_subscribedService != null)
            _subscribedService.Changed += OnServiceChanged;
    }

    private void Unsubscribe()
    {
        if (_subscribedService != null)
        {
            _subscribedService.Changed -= OnServiceChanged;
            _subscribedService = null;
        }
    }

    private void OnServiceChanged(object? sender, EventArgs e)
    {
        Rebuild();
    }

    private void Rebuild()
    {
        if (_sections == null)
            return;

        FocusPlace? place = _isFlyoutChange ? _flyoutPlace : PlaceOf(FocusedElement());
        _sections.Children.Clear();
        _items.Clear();
        ColorPaletteService? service = Service;

        // First, so that it stays in reach however many palettes there are.
        if (service != null)
            _sections.Children.Add(CreateNewPaletteButton());

        if (service != null && !service.RecentColors.IsEmpty)
        {
            AddHeader(Strings.ColorPalette_RecentColors, new PaletteHeader(SwatchKind.Recent, default, -1));
            AddSwatches(
                service.RecentColors.Select(
                    (c, i) => new Swatch(SwatchKind.Recent, default, -1, i, new PaletteColor(c.ToUInt32()))
                )
            );
        }

        _listed = [.. GetEditablePalettes()];
        foreach ((PaletteScope scope, int index, ColorPalette palette) in _listed)
        {
            AddEditablePalette(scope, index, palette);
        }

        ColorPalette defaultPalette = DefaultColorPalette.Create();
        AddHeader(defaultPalette.Name, new PaletteHeader(SwatchKind.Default, default, -1));
        AddSwatches(defaultPalette.Colors.Select((c, i) => new Swatch(SwatchKind.Default, default, -1, i, c)));

        UpdateSelection();

        if (place is not null)
        {
            _placeToRestore = place;
            // After the click or key that caused the change, so a closing menu cannot take the focus back.
            Dispatcher.UIThread.Post(RestoreFocus);
        }
    }

    private Control? FocusedElement() => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;

    private FocusPlace? PlaceOf(Control? focused)
    {
        // Two pickers can be open at once, and the other one's palette puts its own focus back.
        if (focused is null || !this.IsVisualAncestorOf(focused))
            return null;

        for (Control? element = focused; element != null && element != this; element = element.Parent as Control)
        {
            bool ring = focused.Classes.Contains(":focus-visible");
            switch (element.Tag)
            {
                case Swatch swatch:
                    var owner = new PaletteHeader(swatch.Kind, swatch.Scope, swatch.Palette);
                    return new(owner, PaletteOf(owner), swatch, 0, ring);
                case PaletteHeader header:
                    // A header itself takes no focus, so a menu opened on one goes back to its menu button.
                    return new(header, PaletteOf(header), null, focused is Button ? Grid.GetColumn(focused) : 3, ring);
                case null when element is Button { Name: "NewPaletteButton" }:
                    return new(null, null, null, 0, ring);
            }
        }

        return null;
    }

    private ColorPalette? PaletteOf(PaletteHeader header) =>
        _listed.FirstOrDefault(p => p.Scope == header.Scope && p.Index == header.Palette).Palette;

    private void RestoreFocus()
    {
        if (_placeToRestore is not { } place || _sections is null)
            return;
        _placeToRestore = null;

        // Something else has taken the focus in the meantime.
        if (FocusedElement() is { } focused and not TopLevel && focused.IsAttachedToVisualTree())
            return;

        Control? target = FindPlace(place) ?? _sections.Children.OfType<Button>().FirstOrDefault();
        target?.Focus(place.Ring ? NavigationMethod.Tab : NavigationMethod.Unspecified);
    }

    private Control? FindPlace(FocusPlace place)
    {
        if (place.Header is not { } wanted)
            return null;

        // A palette stays the same object when it moves, and keeps its position when it is edited.
        if (_listed.FirstOrDefault(p => ReferenceEquals(p.Palette, place.Palette)) is { Palette: not null } moved)
            wanted = new PaletteHeader(wanted.Kind, moved.Scope, moved.Index);
        Grid? header = _sections!
            .Children.OfType<Grid>()
            .Where(g => g.Tag is PaletteHeader h && h.Kind == wanted.Kind)
            .OrderByDescending(g => ((PaletteHeader)g.Tag!).Scope == wanted.Scope)
            .ThenBy(g => Math.Abs(((PaletteHeader)g.Tag!).Palette - wanted.Palette))
            .FirstOrDefault();
        if (header is null)
            return null;

        IEnumerable<Button> buttons = header.Children.OfType<Button>();
        if (place.Swatch is not { } swatch)
            return buttons.FirstOrDefault(b => Grid.GetColumn(b) == place.Column);

        int next = _sections.Children.IndexOf(header) + 1;
        if (
            next >= _sections.Children.Count
            || _sections.Children[next] is not ColorSwatchPanel panel
            || panel.Children.Count == 0
        )
        {
            return buttons.FirstOrDefault();
        }

        // A picked color goes to the front of the recent ones. A palette, which can hold a color twice, keeps the order.
        ColorPaletteItem? picked =
            swatch.Kind == SwatchKind.Recent
                ? panel.Children.OfType<ColorPaletteItem>().FirstOrDefault(i => ((Swatch)i.Tag!).Color == swatch.Color)
                : null;
        return picked ?? panel.Children[Math.Min(swatch.Index, panel.Children.Count - 1)];
    }

    private void ChangeFromFlyout(Action change)
    {
        _isFlyoutChange = true;
        try
        {
            change();
        }
        finally
        {
            _isFlyoutChange = false;
        }
    }

    private void AddEditablePalette(PaletteScope scope, int index, ColorPalette palette)
    {
        var header = new PaletteHeader(SwatchKind.Editable, scope, index);
        Button add = CreateHeaderButton(Icon.Add, Strings.ColorPalette_AddCurrentColor);
        add.Click += (_, _) =>
            Service?.EditPalette(scope, index, p => p.AddColor(new PaletteColor(CurrentColor.ToUInt32())));
        Button actions = CreateHeaderButton(Icon.MoreHorizontal, Strings.ColorPalette_PaletteActions);
        actions.Click += (_, _) =>
        {
            _flyoutPlace = PlaceOf(actions);
            CreatePaletteMenu(header).ShowAt(actions);
        };
        AddHeader(palette.Name, header, scope == PaletteScope.Project, add, actions);

        if (palette.Colors.IsEmpty)
        {
            _sections!.Children.Add(
                new TextBlock
                {
                    Classes = { "palette-hint" },
                    Text = Strings.ColorPalette_EmptyHint,
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        }
        else
        {
            AddSwatches(palette.Colors.Select((c, i) => new Swatch(SwatchKind.Editable, scope, index, i, c)));
        }
    }

    private void AddHeader(string name, PaletteHeader header, bool isProject = false, params Control[] buttons)
    {
        var grid = new Grid
        {
            Classes = { "palette-header" },
            Tag = header,
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
        };

        if (isProject)
        {
            var icon = new FluentIcon { Classes = { "palette-project-icon" }, Icon = Icon.DocumentFolder };
            ToolTip.SetTip(icon, Strings.ColorPalette_SavedInProject);
            grid.Children.Add(icon);
        }

        var text = new TextBlock { Classes = { "palette-name" }, Text = name };
        Grid.SetColumn(text, 1);
        ToolTip.SetTip(text, name);
        grid.Children.Add(text);

        for (int i = 0; i < buttons.Length; i++)
        {
            Grid.SetColumn(buttons[i], 2 + i);
            grid.Children.Add(buttons[i]);
        }

        _sections!.Children.Add(grid);
    }

    private static Button CreateHeaderButton(Icon icon, string tip)
    {
        var button = new Button
        {
            Classes = { "palette-header-button" },
            Content = new FluentIcon { Icon = icon },
        };
        ToolTip.SetTip(button, tip);
        return button;
    }

    private Button CreateNewPaletteButton()
    {
        var button = new Button
        {
            Name = "NewPaletteButton",
            Classes = { "palette-new-button" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FluentIcon { Icon = Icon.Add },
                    new TextBlock { Text = Strings.ColorPalette_NewPalette },
                },
            },
        };
        button.Click += (_, _) =>
        {
            if (Service is { } service)
            {
                _flyoutPlace = PlaceOf(button);
                AskName(button, Strings.ColorPalette_NewPalette, service.CreatePaletteName(), name =>
                    service.AddPalette(PaletteScope.User, new ColorPalette(name, []))
                );
            }
        };
        return button;
    }

    private void AddSwatches(IEnumerable<Swatch> swatches)
    {
        var panel = new ColorSwatchPanel();
        foreach (Swatch swatch in swatches)
        {
            Color color = Color.FromUInt32(swatch.Color.Argb);
            var item = new ColorPaletteItem
            {
                Classes = { "palette-swatch" },
                Color = color,
                Tag = swatch,
            };
            string tip = FormatTip(swatch.Color);
            ToolTip.SetTip(item, tip);
            AutomationProperties.SetName(item, tip.Replace('\n', ' '));
            panel.Children.Add(item);
            _items.Add(item);
        }

        _sections!.Children.Add(panel);
    }

    private void UpdateSelection()
    {
        Color current = CurrentColor;
        foreach (ColorPaletteItem item in _items)
        {
            item.IsSelected = item.Color == current;
        }
    }

    private void OnItemClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is ColorPaletteItem { Tag: Swatch } item)
        {
            e.Handled = true;
            ColorSelected?.Invoke(this, item.Color);
        }
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        for (
            Control? element = e.Source as Control;
            element != null && element != this;
            element = element.Parent as Control
        )
        {
            FAMenuFlyout? menu = element.Tag switch
            {
                Swatch swatch => CreateSwatchMenu(element, swatch),
                PaletteHeader header => CreatePaletteMenu(header),
                _ => null,
            };

            if (menu != null)
            {
                e.Handled = true;
                // The menu key asks without a pointer, so its menu opens at the focused control instead, such as
                // a header's button.
                if (menu.Items.Count > 0)
                {
                    bool atPointer = e.TryGetPosition(element, out _);
                    _flyoutPlace = PlaceOf(e.Source as Control ?? element);
                    menu.ShowAt(atPointer ? element : e.Source as Control ?? element, showAtPointer: atPointer);
                }

                return;
            }
        }
    }

    private FAMenuFlyout CreatePaletteMenu(PaletteHeader header)
    {
        var menu = new FAMenuFlyout();
        if (Service is not { } service)
            return menu;
        if (header.Kind == SwatchKind.Recent)
        {
            menu.Items.Add(CreateItem(Strings.ColorPalette_ClearRecent, Icon.Eraser, service.ClearRecentColors));
            return menu;
        }

        if (header.Kind != SwatchKind.Editable)
        {
            return menu;
        }

        (PaletteScope scope, int index) = (header.Scope, header.Palette);
        ImmutableArray<ColorPalette> palettes = service.GetPalettes(scope);
        menu.Items.Add(
            CreateItem(Strings.RenameMenu, Icon.Rename, () =>
                AskName((Control?)FindHeader(header) ?? this, Strings.Rename, palettes[index].Name, name =>
                    service.EditPalette(scope, index, p => p.WithName(name))
                )
            )
        );
        menu.Items.Add(
            CreateItem(
                Strings.ColorPalette_MoveUp,
                Icon.ArrowUp,
                () => service.MovePalette(scope, index, index - 1),
                isEnabled: index > 0
            )
        );
        menu.Items.Add(
            CreateItem(
                Strings.ColorPalette_MoveDown,
                Icon.ArrowDown,
                () => service.MovePalette(scope, index, index + 1),
                isEnabled: index < palettes.Length - 1
            )
        );

        if (scope == PaletteScope.User && service.IsAvailable(PaletteScope.Project))
        {
            menu.Items.Add(
                CreateItem(Strings.ColorPalette_SaveInProject, Icon.DocumentFolder, () =>
                    service.MovePaletteToScope(scope, index, PaletteScope.Project)
                )
            );
        }
        else if (scope == PaletteScope.Project)
        {
            menu.Items.Add(
                CreateItem(Strings.ColorPalette_UseInAllProjects, Icon.Globe, () =>
                    service.MovePaletteToScope(scope, index, PaletteScope.User)
                )
            );
        }

        menu.Items.Add(new FAMenuFlyoutSeparator());
        menu.Items.Add(CreateItem(Strings.Delete, Icon.Delete, () => service.RemovePalette(scope, index)));
        return menu;
    }

    private FAMenuFlyout CreateSwatchMenu(Control target, Swatch swatch)
    {
        var menu = new FAMenuFlyout();
        if (Service is not { } service)
            return menu;
        if (swatch.Kind == SwatchKind.Editable)
        {
            (PaletteScope scope, int palette, int index) = (swatch.Scope, swatch.Palette, swatch.Index);
            menu.Items.Add(
                CreateItem(Strings.RenameMenu, Icon.Rename, () =>
                    AskName(
                        target,
                        Strings.Rename,
                        swatch.Color.Name ?? string.Empty,
                        name =>
                            service.EditPalette(scope, palette, p =>
                                p.SetColor(index, swatch.Color with { Name = name.Length > 0 ? name : null })
                            ),
                        allowEmpty: true
                    )
                )
            );

            uint current = CurrentColor.ToUInt32();
            menu.Items.Add(
                CreateItem(
                    Strings.ColorPalette_ReplaceWithCurrentColor,
                    Icon.ColorFill,
                    () =>
                        service.EditPalette(scope, palette, p =>
                            p.SetColor(index, swatch.Color with { Argb = current })
                        ),
                    isEnabled: current != swatch.Color.Argb
                )
            );

            var moveTo = new FAMenuFlyoutSubItem
            {
                Text = Strings.MoveTo,
                IconSource = new FluentIconSource { Icon = Icon.ArrowMove },
            };
            foreach ((PaletteScope Scope, int Index, ColorPalette Palette) destination in GetEditablePalettes())
            {
                if (destination.Scope != scope || destination.Index != palette)
                {
                    moveTo.Items.Add(
                        CreateDestinationItem(destination, () =>
                            service.MoveColor(scope, palette, index, destination.Scope, destination.Index)
                        )
                    );
                }
            }

            if (moveTo.Items.Count > 0)
            {
                menu.Items.Add(moveTo);
            }

            menu.Items.Add(new FAMenuFlyoutSeparator());
            menu.Items.Add(
                CreateItem(Strings.Delete, Icon.Delete, () =>
                    service.EditPalette(scope, palette, p => p.RemoveColor(index))
                )
            );
            return menu;
        }

        // A color of the recent colors or of the default palette is copied into a palette of the user's.
        PaletteColor color = swatch.Color;
        var destinations = GetEditablePalettes().ToArray();
        void AddToNewPalette() =>
            AskName(target, Strings.ColorPalette_NewPalette, service.CreatePaletteName(), name =>
                service.AddPalette(PaletteScope.User, new ColorPalette(name, [color]))
            );

        if (destinations.Length == 0)
        {
            menu.Items.Add(CreateItem(Strings.ColorPalette_AddToNewPalette, Icon.Add, AddToNewPalette));
        }
        else
        {
            var addTo = new FAMenuFlyoutSubItem
            {
                Text = Strings.ColorPalette_AddToPalette,
                IconSource = new FluentIconSource { Icon = Icon.Add },
            };
            foreach ((PaletteScope Scope, int Index, ColorPalette Palette) destination in destinations)
            {
                addTo.Items.Add(
                    CreateDestinationItem(destination, () =>
                        service.EditPalette(destination.Scope, destination.Index, p => p.AddColor(color))
                    )
                );
            }

            addTo.Items.Add(new FAMenuFlyoutSeparator());
            addTo.Items.Add(CreateItem(Strings.ColorPalette_NewPaletteMenu, Icon.Add, AddToNewPalette));
            menu.Items.Add(addTo);
        }

        if (swatch.Kind == SwatchKind.Recent)
        {
            Color recent = Color.FromUInt32(color.Argb);
            menu.Items.Add(
                CreateItem(Strings.ColorPalette_RemoveFromRecent, Icon.Dismiss, () => service.RemoveRecentColor(recent))
            );
        }

        return menu;
    }

    private IEnumerable<(PaletteScope Scope, int Index, ColorPalette Palette)> GetEditablePalettes()
    {
        if (Service is not { } service)
            yield break;
        foreach (PaletteScope scope in (PaletteScope[])[PaletteScope.Project, PaletteScope.User])
        {
            ImmutableArray<ColorPalette> palettes = service.GetPalettes(scope);
            for (int i = 0; i < palettes.Length; i++)
            {
                yield return (scope, i, palettes[i]);
            }
        }
    }

    private Grid? FindHeader(PaletteHeader header)
    {
        return _sections?.Children.OfType<Grid>().FirstOrDefault(g => Equals(g.Tag, header));
    }

    // Asks for a name, then gives the name to apply, trimmed. An empty name keeps the old one unless it may be empty.
    private void AskName(Control target, string header, string text, Action<string> apply, bool allowEmpty = false)
    {
        var flyout = new PaletteNameFlyout(header) { Text = text, Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Confirmed += (_, value) =>
        {
            string name = value?.Trim() ?? string.Empty;
            if (name.Length > 0 || allowEmpty)
            {
                ChangeFromFlyout(() => apply(name));
            }
        };
        flyout.ShowAt(target);
    }

    private FAMenuFlyoutItem CreateItem(string text, Icon? icon, Action action, bool isEnabled = true)
    {
        var item = new FAMenuFlyoutItem { Text = text, IsEnabled = isEnabled };
        if (icon is { } value)
        {
            item.IconSource = new FluentIconSource { Icon = value };
        }

        item.Click += (_, _) => ChangeFromFlyout(action);
        return item;
    }

    private FAMenuFlyoutItem CreateDestinationItem(
        (PaletteScope Scope, int Index, ColorPalette Palette) destination,
        Action action
    )
    {
        Icon? icon = destination.Scope == PaletteScope.Project ? Icon.DocumentFolder : null;
        return CreateItem(destination.Palette.Name, icon, action);
    }

    // The name, if any, over the color as #RRGGBB, or #AARRGGBB when it is not opaque.
    private static string FormatTip(PaletteColor color)
    {
        string hex =
            color.Argb >> 24 == 0xFF
                ? "#" + (color.Argb & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture)
                : ColorPalette.FormatArgb(color.Argb);
        return string.IsNullOrEmpty(color.Name) ? hex : $"{color.Name}\n{hex}";
    }

    private enum SwatchKind
    {
        Recent,
        Editable,
        Default,
    }

    // A color as the view shows it: which list it is in and where. Scope and Palette apply to Editable only.
    private sealed record Swatch(SwatchKind Kind, PaletteScope Scope, int Palette, int Index, PaletteColor Color);

    private sealed record PaletteHeader(SwatchKind Kind, PaletteScope Scope, int Palette);

    // Where the focus was: a swatch or a header's button under a header, or with no header the new palette button.
    private sealed record FocusPlace(
        PaletteHeader? Header,
        ColorPalette? Palette,
        Swatch? Swatch,
        int Column,
        bool Ring
    );
}
