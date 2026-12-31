using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Media.Mattes;

namespace Beutl.Editor.Components.BackgroundRemovalProperties.Views;

public sealed partial class BackgroundRemovalPropertiesEditor : UserControl
{
    // Where the row starts, past the start of the fields below it.
    private const double RowStart = 3;

    private readonly CompositeDisposable _subscriptions = [];
    private readonly PropertyEditorSurface _surface;

    public BackgroundRemovalPropertiesEditor()
        : this(PropertyEditorSurface.Panel)
    {
    }

    internal BackgroundRemovalPropertiesEditor(PropertyEditorSurface surface)
    {
        _surface = surface;
        InitializeComponent();
        status.Margin = new Avalonia.Thickness(RowStart, 0, 0, 0);
        if (surface.ShowsFields())
        {
            rows.Spacing = PropertyFieldsPanel.Gap;
            properties.ItemsPanel = PropertyFieldsPanel.Template;
        }

        stopButton.Click += OnActionClick;
        linkButton.Click += OnActionClick;
        pickButton.Click += (_, _) => (DataContext as BackgroundRemovalPropertiesViewModel)?.TogglePicking();
        brushButton.Click += (_, _) => (DataContext as BackgroundRemovalPropertiesViewModel)?.ToggleBrush();
        clearBrushButton.Click += (_, _) => (DataContext as BackgroundRemovalPropertiesViewModel)?.ClearBrushFixes();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _subscriptions.Clear();
        if (DataContext is not BackgroundRemovalPropertiesViewModel viewModel) return;

        var converter = PropertyEditorContextToViewConverter.For(_surface);
        properties.ItemTemplate = new FuncDataTemplate<object?>(
            (item, _) => Build(viewModel, converter, item), supportsRecycling: false);
        properties.ItemsSource = viewModel.Properties;
        subjects.Content = null;
        if (viewModel.Subjects is { } context && converter.Build(context) is { } field)
        {
            // As a row of the list gets it, for the menu of the field.
            subjects.DataContext = context;
            subjects.Content = field;
            if ((field as BackgroundRemovalSubjectsEditor
                ?? field.GetLogicalDescendants().OfType<BackgroundRemovalSubjectsEditor>().FirstOrDefault()) is { } words)
            {
                Action<BackgroundRemovalSubjects, bool> chosen = viewModel.ChooseSubjects;
                words.Chosen += chosen;
                _subscriptions.Add(Disposable.Create(() => words.Chosen -= chosen));
            }
        }

        _subscriptions.Add(viewModel.ShowsSubjects.Subscribe(shows => subjects.IsVisible = shows));
        _subscriptions.Add(viewModel.ShowsPickButton.Subscribe(shows => pickButton.IsVisible = shows));
        _subscriptions.Add(viewModel.CanStartPicking.Subscribe(can => pickButton.IsEnabled = brushButton.IsEnabled = can));
        _subscriptions.Add(viewModel.ShowsBrush.Subscribe(shows => brushButton.IsVisible = shows));
        _subscriptions.Add(viewModel.BrushPlaces.Subscribe(places =>
        {
            brushFixes.IsVisible = places is not null;
            brushPlaces.Text = places;
        }));
        _subscriptions.Add(viewModel.Row.Subscribe(Show));
    }

    private Control? Build(
        BackgroundRemovalPropertiesViewModel viewModel, PropertyEditorContextToViewConverter converter, object? item)
    {
        if (item is not IPropertyEditorContext context || converter.Build(context) is not { } control) return null;

        if (context is PropertyEditorViewModel editor && viewModel.Effect is { } effect)
        {
            IProperty? property = editor.PropertyAdapter.GetEngineProperty();
            if (ReferenceEquals(property, effect.Accuracy) && !viewModel.ShowsAccuracy
                || ReferenceEquals(property, effect.ReduceFlicker) && !viewModel.ShowsReduceFlicker)
            {
                control.IsVisible = false;
            }
        }

        // An image has no flicker to reduce, and its field of inversion keeps the half of the row that it has beside that one.
        if (viewModel.Effect is { } removal && context is PropertyEditorViewModel last
            && ReferenceEquals(last.PropertyAdapter.GetEngineProperty(), removal.Invert)
            && !viewModel.ShowsReduceFlicker && _surface.ShowsFields())
        {
            return new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                ColumnSpacing = PropertyFieldsPanel.Gap,
                Children = { control },
            };
        }

        return control;
    }

    private void Show(BackgroundRemovalRow? row)
    {
        status.IsVisible = row is not null;
        if (row is null) return;

        bool hasMark = row.Mark != BackgroundRemovalMark.None;
        mark.IsVisible = hasMark;
        waitingMark.IsVisible = row.Mark == BackgroundRemovalMark.Waiting;
        stoppedMark.IsVisible = row.Mark == BackgroundRemovalMark.Stopped;
        failedMark.IsVisible = row.Mark == BackgroundRemovalMark.Failed;
        warningMark.IsVisible = row.Mark == BackgroundRemovalMark.Warning;

        var inlines = new InlineCollection { new Run(row.Text) };
        if (row.Detail is { } detail)
        {
            var rest = new Run($" {detail}");
            rest.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("TextSecondaryBrush"));
            inlines.Add(rest);
        }

        text.Inlines = inlines;
        text.FontFeatures = [FontFeature.Parse("tnum")];
        ToolTip.SetTip(status, row.ToolTip);

        stopButton.IsVisible = row.Action is BackgroundRemovalAction.Stop or BackgroundRemovalAction.CancelPickerDownload;
        string cancel = row.Action == BackgroundRemovalAction.CancelPickerDownload
            ? Strings.Cancel
            : GraphicsStrings.BackgroundRemoval_StopAnalysis;
        ToolTip.SetTip(stopButton, cancel);
        AutomationProperties.SetName(stopButton, cancel);
        string? link = row.Action switch
        {
            BackgroundRemovalAction.Resume => GraphicsStrings.BackgroundRemoval_Resume,
            BackgroundRemovalAction.Retry or BackgroundRemovalAction.PickAgain => ComponentStrings.Retry,
            BackgroundRemovalAction.GoToHidden => GraphicsStrings.BackgroundRemoval_GoTo,
            _ => null,
        };
        linkButton.IsVisible = link is not null;
        linkButton.Content = link;

        progress.IsVisible = row.Progress is not null || row.IsIndeterminate;
        progress.IsIndeterminate = row.IsIndeterminate;
        progress.Value = row.Progress ?? 0;
    }

    private void OnActionClick(object? sender, RoutedEventArgs e)
        => (DataContext as BackgroundRemovalPropertiesViewModel)?.Act();
}
