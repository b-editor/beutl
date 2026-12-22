using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.HtmlClipProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Graphics;

namespace Beutl.Editor.Components.HtmlClipProperties.Views;

public sealed partial class HtmlClipPropertiesEditor : UserControl
{
    // How often a page on screen is looked at for a change that was made to it outside Beutl.
    private static readonly TimeSpan s_fileCheckInterval = TimeSpan.FromMilliseconds(500);

    private readonly Dictionary<HtmlVariableItemViewModel, HtmlVariableItemView> _rows = [];
    private readonly DispatcherTimer _fileCheckTimer = new() { Interval = s_fileCheckInterval };
    private HtmlClipPropertiesViewModel? _viewModel;
    private IDisposable? _subscription;

    public HtmlClipPropertiesEditor()
    {
        Resources["ViewModelToViewConverter"] = PropertyEditorContextToViewConverter.Instance;
        InitializeComponent();
        ExpandTransitionHelper.Attach(variablesToggle, variablesContent);
        _fileCheckTimer.Tick += (_, _) => _viewModel?.RefreshIfFileChanged();
    }

    private HtmlClipPropertiesViewModel? ViewModel => DataContext as HtmlClipPropertiesViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Unsubscribe();
        ClearRows();
        _viewModel = ViewModel;
        if (TopLevel.GetTopLevel(this) is not null)
        {
            Subscribe();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe();
        _fileCheckTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _fileCheckTimer.Stop();
        Unsubscribe();
    }

    private void Subscribe()
    {
        if (_viewModel is not { } viewModel || _subscription is not null) return;

        viewModel.RowsChanged += OnRowsChanged;
        IDisposable expanded = viewModel.IsOtherClipVariablesExpanded.Skip(1).Subscribe(ShowOtherClipRows);
        _subscription = Disposable.Create(() =>
        {
            viewModel.RowsChanged -= OnRowsChanged;
            expanded.Dispose();
        });
        SyncRows();
    }

    private void Unsubscribe()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    private void OnRowsChanged(object? sender, EventArgs e) => SyncRows();

    // The rows of the variables that the clips use, then the header of the other clips' variables, then those. A row that is
    // already there is moved and not taken out, which would drop its focus.
    private void SyncRows()
    {
        if (_viewModel is not { } viewModel) return;

        List<HtmlVariableItemView> used = [.. viewModel.Variables.Except(viewModel.OtherClipVariables).Select(RowFor)];
        List<HtmlVariableItemView> others = [.. viewModel.OtherClipVariables.Select(RowFor)];

        // A row with the focus that moves into the closed group keeps it by opening the group.
        if (others.Exists(row => row.IsKeyboardFocusWithin))
        {
            viewModel.IsOtherClipVariablesExpanded.Value = true;
        }

        foreach (HtmlVariableItemView row in used)
        {
            ShowRow(row, true);
        }

        foreach (HtmlVariableItemView row in others)
        {
            ShowRow(row, viewModel.IsOtherClipVariablesExpanded.Value);
        }

        Control[] order = [.. used, otherClipVariablesToggle, .. others];
        Avalonia.Controls.Controls children = variablesList.Children;
        foreach ((HtmlVariableItemViewModel item, HtmlVariableItemView row) in _rows.Where(pair => !order.Contains(pair.Value)).ToArray())
        {
            _rows.Remove(item);
            children.Remove(row);
            row.DataContext = null;
        }

        for (int i = 0; i < order.Length; i++)
        {
            int at = children.IndexOf(order[i]);
            if (at < 0)
            {
                children.Insert(i, order[i]);
            }
            else if (at != i)
            {
                children.Move(at, i);
            }
        }
    }

    private HtmlVariableItemView RowFor(HtmlVariableItemViewModel item)
    {
        if (!_rows.TryGetValue(item, out HtmlVariableItemView? row))
        {
            _rows.Add(item, row = new HtmlVariableItemView { DataContext = item });
        }

        return row;
    }

    private void ClearRows()
    {
        foreach (HtmlVariableItemView row in _rows.Values)
        {
            variablesList.Children.Remove(row);
            row.DataContext = null;
        }

        _rows.Clear();
    }

    private static void ShowRow(Control row, bool shown)
    {
        UiMotion.Cancel(row);
        row.Opacity = 1;
        row.IsVisible = shown;
    }

    // Opening and closing the group moves as the other sections of the panel do.
    private void ShowOtherClipRows(bool expanded)
    {
        foreach (HtmlVariableItemViewModel item in _viewModel!.OtherClipVariables)
        {
            if (!_rows.TryGetValue(item, out HtmlVariableItemView? row)) continue;

            if (expanded)
            {
                row.IsVisible = true;
                UiMotion.Reveal(row, ExpandTransitionHelper.DefaultDuration);
            }
            else if (row.IsVisible)
            {
                UiMotion.FadeOut(row, UiMotion.Fast, () =>
                {
                    row.IsVisible = false;
                    row.Opacity = 1;
                });
            }
        }
    }

    private void SyncVariables_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.SyncVariables();

    private void AddTextVariable_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.AddVariable(typeof(HtmlTextVariable));

    private void AddNumberVariable_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.AddVariable(typeof(HtmlNumberVariable));

    private void AddColorVariable_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.AddVariable(typeof(HtmlColorVariable));

    private void AddBooleanVariable_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.AddVariable(typeof(HtmlBooleanVariable));
}
