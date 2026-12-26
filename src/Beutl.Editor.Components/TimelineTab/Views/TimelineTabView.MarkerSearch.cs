using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    private void SearchMarkers_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button)
            ShowMarkerSearch(button);
        else
            Dispatcher.UIThread.Post(() => ShowMarkerSearch(Scale), DispatcherPriority.Input);
    }

    private void ShowMarkerSearch(Control anchor)
    {
        if (!IsLoaded || ViewModel is not { } viewModel)
            return;

        var search = new TextBox { Name = "MarkerSearchBox", PlaceholderText = Strings.MarkerSearch_Prompt };
        AutomationProperties.SetName(search, Strings.MarkerSearch_Prompt);
        var results = new ListBox
        {
            Name = "MarkerSearchResults",
            MaxHeight = 245,
            ItemTemplate = new FuncDataTemplate<MarkerSearch.Result>(
                (item, _) => item is null ? null : CreateMarkerSearchRow(item, viewModel)
            ),
        };
        AutomationProperties.SetName(results, Strings.MarkerSearch_Title);
        var empty = new TextBlock
        {
            Text = Strings.MarkerSearch_Empty,
            Margin = new Thickness(4),
            Opacity = 0.75,
        };
        var panel = new StackPanel
        {
            Width = 280,
            Spacing = 8,
            Children = { search, results, empty },
        };
        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
        Refresh();
        search.TextChanged += (_, _) => Refresh();
        flyout.Opened += (_, _) => search.Focus();
        results.DoubleTapped += (_, e) =>
        {
            if (
                e.Source is Visual visual
                && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is MarkerSearch.Result item
            )
            {
                Activate(item);
                e.Handled = true;
            }
        };
        panel.AddHandler(
            KeyDownEvent,
            (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    flyout.Hide();
                    e.Handled = true;
                }
                else if (e.Key is Key.Enter or Key.Return)
                {
                    Activate(
                        results.SelectedItem as MarkerSearch.Result
                            ?? (search.IsFocused ? results.Items.FirstOrDefault() as MarkerSearch.Result : null)
                    );
                    e.Handled = true;
                }
                else if (search.IsFocused && (e.Key is Key.Up or Key.Down) && results.ItemCount > 0)
                {
                    results.SelectedIndex = Math.Clamp(
                        results.SelectedIndex + (e.Key == Key.Down ? 1 : -1),
                        0,
                        results.ItemCount - 1
                    );
                    results.ScrollIntoView(results.SelectedIndex);
                    e.Handled = true;
                }
            },
            RoutingStrategies.Tunnel
        );
        flyout.ShowAt(anchor);

        void Refresh()
        {
            var matches = MarkerSearch.Find(viewModel.Scene, search.Text);
            results.ItemsSource = matches;
            results.SelectedIndex = -1;
            results.IsVisible = matches.Length > 0;
            empty.IsVisible = matches.Length == 0;
        }

        void Activate(MarkerSearch.Result? result)
        {
            if (!ReferenceEquals(ViewModel, viewModel))
            {
                flyout.Hide();
                return;
            }

            if (result is null)
                return;
            if (!result.TryGetCurrentTime(viewModel.Scene, out var time))
            {
                Refresh();
                search.Focus();
                return;
            }

            viewModel.Seek(time);
            flyout.Hide();
        }
    }

    private static Control CreateMarkerSearchRow(MarkerSearch.Result item, TimelineTabViewModel viewModel)
    {
        string name = string.IsNullOrWhiteSpace(item.Marker.Name.Value)
            ? Strings.MarkerSearch_Unnamed
            : item.Marker.Name.Value;
        string source = Strings.Scene;
        if (item.Owner is { } owner && item.Marker is ElementMarker marker)
        {
            source = string.IsNullOrWhiteSpace(owner.Name.Value) ? Strings.Element : owner.Name.Value;
            if (marker.TargetsProperty)
                source += $" · {MarkerEditing.DescribeTarget(marker, owner) ?? marker.PropertyName.Value}";
        }

        string time = CommandPaletteInput.FormatTimecode(
            item.SceneTime,
            viewModel.FrameRate.Value,
            viewModel.TimeDisplayFormat.Value
        );
        var row = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = name,
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                new TextBlock
                {
                    Text = $"{time} · {source}",
                    Opacity = 0.75,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        };
        if (item.Marker.Note.Value is { } note && !string.IsNullOrWhiteSpace(note))
        {
            row.Children.Add(
                new TextBlock
                {
                    Text = note,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                }
            );
            ToolTip.SetTip(row, note);
        }

        return row;
    }
}
