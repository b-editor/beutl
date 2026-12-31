using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Media.Mattes;

namespace Beutl.Editor.Components.BackgroundRemovalProperties.Views;

public sealed partial class BackgroundRemovalPropertiesEditor : UserControl
{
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
        if (surface.ShowsFields())
        {
            rows.Spacing = PropertyFieldsPanel.Gap;
            properties.ItemsPanel = PropertyFieldsPanel.Template;
        }

        status.ActionClick += () => (DataContext as BackgroundRemovalPropertiesViewModel)?.Act();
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
        => status.Show(row is null ? null : new EffectStatus(
            row.Text,
            row.Detail,
            row.Mark switch
            {
                BackgroundRemovalMark.Waiting => EffectStatusMark.Waiting,
                BackgroundRemovalMark.Stopped => EffectStatusMark.Stopped,
                BackgroundRemovalMark.Failed => EffectStatusMark.Failed,
                BackgroundRemovalMark.Warning => EffectStatusMark.Warning,
                _ => EffectStatusMark.None,
            },
            row.Action switch
            {
                BackgroundRemovalAction.Stop => GraphicsStrings.BackgroundRemoval_StopAnalysis,
                BackgroundRemovalAction.CancelPickerDownload => Strings.Cancel,
                _ => null,
            },
            row.Action switch
            {
                BackgroundRemovalAction.Resume => GraphicsStrings.BackgroundRemoval_Resume,
                BackgroundRemovalAction.Retry or BackgroundRemovalAction.PickAgain => ComponentStrings.Retry,
                BackgroundRemovalAction.GoToHidden => GraphicsStrings.BackgroundRemoval_GoTo,
                _ => null,
            },
            row.Progress,
            row.IsIndeterminate,
            row.ToolTip));
}
